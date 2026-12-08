using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using NodeRunner.Render;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NodeRunner.App.Diagnostics;

// Frame measurements recorded while the NODERUNNER_FRAME_STATS environment variable names a file: CPU and GPU time of
// each part of a frame, garbage collections, memory and what was on screen. Written when NodeRunner closes: a summary
// in that file, every frame in a .csv beside it. Off, it costs one null check per mark.
internal sealed class FrameTimings : IDisposable
{
    public enum Phase { Input, Interface, Viewers, Picking, World, Overlay, Present, Requests }

    // Finer parts of some phases, in the order they run; what a phase spends outside its parts shows as its rest.
    public enum Part
    {
        UiBuild, UiRender,
        Setup, MapUpdate, Shadows, SkyAndCulling, Solid, Grass, Lighting, RayList, RayStarts, RayWater, RayTrace, RayTracing, Water, Translucent, Extras, Effects,
        Finish, Layers, Marks,
        Blur, UiDraw,
        Swap, ExtraWindows,
    }

    public readonly record struct Sample(Vector3 Camera, bool Loading, int DrawnObjects, long DrawnTriangles, int LoadedModels,
        int PendingModels, long ModelGpuBytes, int Holes = 0, float HoleSize = 0f);

    private enum Value
    {
        Time, Interval, CpuTotal, GpuTotal, AllocKb, GcPauseMs, Gen0, Gen1, Gen2, MovedM, Loading, Drawn, TrianglesK, Models,
        Pending, ModelGpuMb, ManagedMb, CommittedMb, PrivateMb, VideoUsedMb, Holes, HoleSize,
    }

    private static readonly int PhaseCount = Enum.GetValues<Phase>().Length;
    private static readonly int PartCount = Enum.GetValues<Part>().Length;
    private static readonly int ValueCount = Enum.GetValues<Value>().Length;
    private static readonly int CpuPhases = 0, CpuParts = PhaseCount, GpuPhases = PhaseCount + PartCount,
        GpuParts = 2 * PhaseCount + PartCount, Values = 2 * (PhaseCount + PartCount);
    private static readonly int Stride = Values + ValueCount;
    private const int MaxFrames = 1 << 16;
    private const int GpuLatency = 6;
    private const int StampsPerFrame = 48;

    private readonly string _path;
    private readonly float[] _data = new float[MaxFrames * Stride];
    private readonly int[] _collections = new int[3];
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly List<string> _memoryTimeline = [];
    private int _frames;
    private long _frameStart, _mark, _partMark, _bytesAtStart, _previousStart;
    private TimeSpan _pauseAtStart;
    private Vector3? _lastCamera;
    private float _managed, _committed, _private, _videoUsed;
    private double _nextTimeline;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIAdapter3? _adapter;
    private GpuFrame[] _gpu = [];
    private GpuFrame? _open;

    private sealed class GpuFrame(ID3D11Device device)
    {
        public readonly ID3D11Query Disjoint = device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
        public readonly ID3D11Query[] Stamps = Enumerable.Range(0, StampsPerFrame)
            .Select(_ => device.CreateQuery(new QueryDescription(QueryType.Timestamp))).ToArray();
        public readonly int[] Keys = new int[StampsPerFrame];
        public int Count;
        public int Frame = -1;

        public void Dispose()
        {
            Disjoint.Dispose();
            foreach (var stamp in Stamps)
                stamp.Dispose();
        }
    }

    private FrameTimings(string path) => _path = path;

    public static FrameTimings? FromEnvironment() =>
        Environment.GetEnvironmentVariable("NODERUNNER_FRAME_STATS") is { Length: > 0 } path ? new FrameTimings(path) : null;

    // Lines describing the PC, the window and the settings, asked for when the summary is written.
    public Func<IEnumerable<string>>? Context { get; set; }

    public int Frames => _frames;

    private int Row(int frame) => (frame % MaxFrames) * Stride;

    public void Begin(GraphicsDevice? graphics)
    {
        _frameStart = _mark = _partMark = Stopwatch.GetTimestamp();
        if (_frames == 0)
        {
            for (int g = 0; g < 3; g++)
                _collections[g] = GC.CollectionCount(g);
        }
        _bytesAtStart = GC.GetAllocatedBytesForCurrentThread();
        _pauseAtStart = GC.GetTotalPauseDuration();
        int row = Row(_frames);
        Array.Clear(_data, row, Stride);
        Array.Fill(_data, float.NaN, row + GpuPhases, PhaseCount + PartCount);
        _data[row + Values + (int)Value.GpuTotal] = float.NaN;
        if (graphics is null || graphics.IsSoftware)
            return;
        try
        {
            if (!ReferenceEquals(graphics.Device, _device))
                Attach(graphics);
            var frame = _gpu[_frames % GpuLatency];
            if (frame.Frame >= 0)
                Collect(frame);
            _context!.Begin(frame.Disjoint);
            frame.Count = 0;
            frame.Frame = _frames;
            _open = frame;
            Stamp(-1);
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            _open = null;
        }
    }

    // The phase that has just ended.
    public void Mark(Phase phase)
    {
        long now = Stopwatch.GetTimestamp();
        _data[Row(_frames) + CpuPhases + (int)phase] += (float)Stopwatch.GetElapsedTime(_mark, now).TotalMilliseconds;
        _mark = _partMark = now;
        Stamp((int)phase);
    }

    // A part of the current phase that has just ended (since the phase began or the last part).
    public void MarkPart(Part part)
    {
        long now = Stopwatch.GetTimestamp();
        _data[Row(_frames) + CpuParts + (int)part] += (float)Stopwatch.GetElapsedTime(_partMark, now).TotalMilliseconds;
        _partMark = now;
        Stamp(PhaseCount + (int)part);
    }

    public void End(Sample sample)
    {
        int row = Row(_frames);
        if (_open is { } open)
        {
            try
            {
                _context!.End(open.Disjoint);
            }
            catch (SharpGen.Runtime.SharpGenException)
            {
                open.Frame = -1;
            }
            _open = null;
        }
        float Set(Value value, float v) => _data[row + Values + (int)value] = v;
        double time = Stopwatch.GetElapsedTime(_started, _frameStart).TotalSeconds;
        Set(Value.Time, (float)time);
        Set(Value.Interval, _previousStart == 0 ? float.NaN : (float)Stopwatch.GetElapsedTime(_previousStart, _frameStart).TotalMilliseconds);
        float cpu = 0;
        for (int p = 0; p < PhaseCount; p++)
            cpu += _data[row + CpuPhases + p];
        Set(Value.CpuTotal, cpu);
        Set(Value.AllocKb, (GC.GetAllocatedBytesForCurrentThread() - _bytesAtStart) / 1024f);
        Set(Value.GcPauseMs, (float)(GC.GetTotalPauseDuration() - _pauseAtStart).TotalMilliseconds);
        for (int g = 0; g < 3; g++)
        {
            int count = GC.CollectionCount(g);
            Set(Value.Gen0 + g, count - _collections[g]);
            _collections[g] = count;
        }
        Set(Value.MovedM, _lastCamera is { } last ? Vector3.Distance(last, sample.Camera) : 0f);
        _lastCamera = sample.Camera;
        Set(Value.Loading, sample.Loading ? 1 : 0);
        Set(Value.Drawn, sample.DrawnObjects);
        Set(Value.TrianglesK, sample.DrawnTriangles / 1000f);
        Set(Value.Models, sample.LoadedModels);
        Set(Value.Pending, sample.PendingModels);
        Set(Value.ModelGpuMb, sample.ModelGpuBytes / 1048576f);
        Set(Value.Holes, sample.Holes);
        Set(Value.HoleSize, sample.HoleSize);
        if (_frames % 30 == 0)
            SampleMemory(_frames % 120 == 0);
        Set(Value.ManagedMb, _managed);
        Set(Value.CommittedMb, _committed);
        Set(Value.PrivateMb, _private);
        Set(Value.VideoUsedMb, _videoUsed);
        if (time >= _nextTimeline)
        {
            _nextTimeline = time + 10;
            var pc = World.ModelMemoryBudget.Read();
            _memoryTimeline.Add(string.Create(CultureInfo.InvariantCulture,
                $"{time,7:0} s  managed {_managed,6:0} MB  GC committed {_committed,6:0} MB  private {_private,6:0} MB  working set {Environment.WorkingSet >> 20,5} MB  video used {_videoUsed,6:0} MB  models on GPU {sample.ModelGpuBytes >> 20,5} MB  models {sample.LoadedModels,6}  pending {sample.PendingModels,4}  PC commit free {(pc?.CommitFree ?? 0) >> 20,6} / {(pc?.CommitLimit ?? 0) >> 20} MB  RAM free {(pc?.PhysicalFree ?? 0) >> 20,6} / {(pc?.PhysicalTotal ?? 0) >> 20} MB"));
        }
        _previousStart = _frameStart;
        _frames++;
    }

    private void SampleMemory(bool withProcess)
    {
        _managed = GC.GetTotalMemory(false) / 1048576f;
        _committed = GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576f;
        if (withProcess || _private == 0)
        {
            _process.Refresh();
            _private = _process.PrivateMemorySize64 / 1048576f;
        }
        try
        {
            if (_adapter is not null)
                _videoUsed = _adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local).CurrentUsage / 1048576f;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            _adapter = null;
        }
    }

    private void Attach(GraphicsDevice graphics)
    {
        foreach (var frame in _gpu)
            frame.Dispose();
        _adapter?.Dispose();
        _device = graphics.Device;
        _context = graphics.Context;
        _gpu = Enumerable.Range(0, GpuLatency).Select(_ => new GpuFrame(_device)).ToArray();
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        _adapter = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
    }

    private void Stamp(int key)
    {
        if (_open is not { } frame || frame.Count >= StampsPerFrame)
            return;
        _context!.End(frame.Stamps[frame.Count]);
        frame.Keys[frame.Count++] = key;
    }

    private unsafe bool TryRead<T>(ID3D11Query query, out T value) where T : unmanaged
    {
        T result;
        var code = _context!.GetData(query, (IntPtr)(&result), (uint)sizeof(T), AsyncGetDataFlags.DoNotFlush);
        value = result;
        return code.Code == 0;
    }

    // The GPU times of a frame a few frames old (lost if the card has not finished it yet).
    private void Collect(GpuFrame frame)
    {
        int index = frame.Frame;
        frame.Frame = -1;
        if (index < _frames - MaxFrames + 1 || frame.Count < 2)
            return;
        if (!TryRead(frame.Disjoint, out QueryDataTimestampDisjoint disjoint) || disjoint.Disjoint || disjoint.Frequency == 0)
            return;
        Span<ulong> stamps = stackalloc ulong[frame.Count];
        for (int i = 0; i < frame.Count; i++)
        {
            if (!TryRead(frame.Stamps[i], out stamps[i]))
                return;
        }
        int row = Row(index);
        double toMs = 1000.0 / disjoint.Frequency;
        Array.Fill(_data, 0f, row + GpuPhases, PhaseCount + PartCount);
        ulong phaseStart = stamps[0], previous = stamps[0];
        for (int i = 1; i < frame.Count; i++)
        {
            int key = frame.Keys[i];
            if (key < PhaseCount)
            {
                _data[row + GpuPhases + key] += (float)((stamps[i] - phaseStart) * toMs);
                phaseStart = stamps[i];
            }
            else
                _data[row + GpuParts + key - PhaseCount] += (float)((stamps[i] - previous) * toMs);
            previous = stamps[i];
        }
        _data[row + Values + (int)Value.GpuTotal] = (float)((stamps[frame.Count - 1] - stamps[0]) * toMs);
    }

    private static Phase PhaseOf(Part part) => part switch
    {
        <= FrameTimings.Part.UiRender => Phase.Interface,
        <= FrameTimings.Part.Marks => Phase.World,
        <= FrameTimings.Part.UiDraw => Phase.Overlay,
        _ => Phase.Present,
    };

    public string Summary()
    {
        int count = Math.Min(_frames, MaxFrames);
        int first = _frames - count;
        var rows = Enumerable.Range(first, count).Select(Row).ToArray();
        float V(int row, Value value) => _data[row + Values + (int)value];
        // The first frames (window opening, first load) are left out of the statistics.
        var steady = rows.Skip(Math.Min(30, rows.Length)).ToArray();
        var text = new StringBuilder();
        var culture = CultureInfo.InvariantCulture;
        void Add(FormattableString line) => text.AppendLine(line.ToString(culture));

#if DEBUG
        const string build = "Debug";
#else
        const string build = "Release";
#endif
        Add($"NodeRunner frame measurements ({build} build), {DateTime.Now:yyyy-MM-dd HH:mm}");
        Add($"frames {_frames} (last {count} kept), {Stopwatch.GetElapsedTime(_started).TotalSeconds:0.0} s; statistics leave out the first 30 frames");
        text.AppendLine();
        try
        {
            foreach (var line in Context?.Invoke() ?? [])
                text.AppendLine(line);
        }
        catch (Exception ex)
        {
            text.AppendLine("context: " + ex.Message);
        }
        text.AppendLine();

        static float[] Sorted(IEnumerable<float> values) => values.Where(v => !float.IsNaN(v)).Order().ToArray();
        static float At(float[] sorted, double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
        string Stats(IEnumerable<float> values, bool full = true)
        {
            var s = Sorted(values);
            if (s.Length == 0)
                return full ? $"{"-",8} {"-",8} {"-",8} {"-",8} {"-",8}" : $"{"-",8} {"-",8} {"-",8} {"-",8}";
            return full
                ? string.Create(culture, $"{At(s, 0.5),8:0.000} {At(s, 0.95),8:0.000} {At(s, 0.99),8:0.000} {s[^1],8:0.000} {s.Average(),8:0.000}")
                : string.Create(culture, $"{At(s, 0.5),8:0.000} {At(s, 0.95),8:0.000} {At(s, 0.99),8:0.000} {s.Average(),8:0.000}");
        }

        void Table(string title, int[] set)
        {
            text.AppendLine($"== {title} ({set.Length} frames) ==");
            if (set.Length == 0)
                return;
            text.AppendLine("part                 CPU p50  CPU p95  CPU p99  CPU max CPU mean |  GPU p50  GPU p95  GPU p99 GPU mean");
            for (int p = 0; p < PhaseCount; p++)
            {
                int phase = p;
                text.AppendLine($"{(Phase)p,-18} {Stats(set.Select(r => _data[r + CpuPhases + phase]))} | {Stats(set.Select(r => _data[r + GpuPhases + phase]), false)}");
                var parts = Enum.GetValues<Part>().Where(part => PhaseOf(part) == (Phase)p).ToArray();
                if (parts.Length == 0)
                    continue;
                foreach (var part in parts)
                    text.AppendLine($"  {part,-16} {Stats(set.Select(r => _data[r + CpuParts + (int)part]))} | {Stats(set.Select(r => _data[r + GpuParts + (int)part]), false)}");
                text.AppendLine($"  {"(rest)",-16} {Stats(set.Select(r => _data[r + CpuPhases + phase] - parts.Sum(part => _data[r + CpuParts + (int)part])))} | {Stats(set.Select(r => _data[r + GpuPhases + phase] - parts.Sum(part => _data[r + GpuParts + (int)part])), false)}");
            }
            text.AppendLine($"{"cpu total",-18} {Stats(set.Select(r => V(r, Value.CpuTotal)))} | {Stats(set.Select(r => V(r, Value.GpuTotal)), false)}");
            text.AppendLine($"{"interval",-18} {Stats(set.Select(r => V(r, Value.Interval)))}");
            text.AppendLine($"{"alloc KB",-18} {Stats(set.Select(r => V(r, Value.AllocKb)))}");
            text.AppendLine($"{"GC pause ms",-18} {Stats(set.Select(r => V(r, Value.GcPauseMs)))}");
            text.AppendLine($"{"drawn objects",-18} {Stats(set.Select(r => V(r, Value.Drawn)))}");
            text.AppendLine($"{"triangles (k)",-18} {Stats(set.Select(r => V(r, Value.TrianglesK)))}");
            text.AppendLine($"{"pending models",-18} {Stats(set.Select(r => V(r, Value.Pending)))}");
            text.AppendLine($"{"holes (objects)",-18} {Stats(set.Select(r => V(r, Value.Holes)))}");
            text.AppendLine($"{"hole size",-18} {Stats(set.Select(r => V(r, Value.HoleSize)))}; frames with holes {(set.Length > 0 ? set.Count(r => V(r, Value.Holes) > 0) * 100.0 / set.Length : 0):0.0} %");
            int Over(float ms) => set.Count(r => V(r, Value.Interval) > ms);
            Add($"frames over 16.7 ms: {Over(16.7f)}, over 33 ms: {Over(33.3f)}, over 50 ms: {Over(50f)}, over 100 ms: {Over(100f)}, over 500 ms: {Over(500f)}");
            text.AppendLine();
        }

        Table("all frames", steady);
        var notLoading = steady.Where(r => V(r, Value.Loading) == 0).ToArray();
        Table("camera still, map not loading", notLoading.Where(r => V(r, Value.MovedM) == 0).ToArray());
        Table("camera moving, map not loading", notLoading.Where(r => V(r, Value.MovedM) > 0).ToArray());
        Table("map loading", steady.Where(r => V(r, Value.Loading) != 0).ToArray());

        text.AppendLine("== garbage collector ==");
        Add($"collections gen0 {steady.Sum(r => V(r, Value.Gen0)):0}, gen1 {steady.Sum(r => V(r, Value.Gen1)):0}, gen2 {steady.Sum(r => V(r, Value.Gen2)):0}; total pause {steady.Sum(r => V(r, Value.GcPauseMs)):0} ms; frames paused > 2 ms: {steady.Count(r => V(r, Value.GcPauseMs) > 2)}, > 10 ms: {steady.Count(r => V(r, Value.GcPauseMs) > 10)}; longest {(steady.Length > 0 ? steady.Max(r => V(r, Value.GcPauseMs)) : 0):0.0} ms");
        Add($"GC settings: server {System.Runtime.GCSettings.IsServerGC}, latency {System.Runtime.GCSettings.LatencyMode}");
        text.AppendLine();

        text.AppendLine("== 40 slowest frames (not loading) ==");
        text.AppendLine("frame    time s  interval   cpu    gpu   gc ms gen    moved m pending drawn  biggest CPU parts");
        foreach (int r in notLoading.OrderByDescending(r => V(r, Value.Interval)).Take(40))
        {
            var biggest = Enum.GetValues<Part>().Select(p => (Name: p.ToString(), Ms: _data[r + CpuParts + (int)p]))
                .Concat(Enum.GetValues<Phase>().Select(p => (Name: p + "(phase)", Ms: _data[r + CpuPhases + (int)p])))
                .Where(x => !x.Name.EndsWith("(phase)", StringComparison.Ordinal) || Enum.GetValues<Part>().All(part => PhaseOf(part).ToString() + "(phase)" != x.Name))
                .OrderByDescending(x => x.Ms).Take(3).Select(x => string.Create(culture, $"{x.Name} {x.Ms:0.0}"));
            string gen = V(r, Value.Gen2) > 0 ? "2" : V(r, Value.Gen1) > 0 ? "1" : V(r, Value.Gen0) > 0 ? "0" : "-";
            int frame = first + Array.IndexOf(rows, r);
            Add($"{frame,6} {V(r, Value.Time),8:0.0} {V(r, Value.Interval),8:0.0} {V(r, Value.CpuTotal),6:0.0} {V(r, Value.GpuTotal),6:0.0} {V(r, Value.GcPauseMs),6:0.0} {gen,3} {V(r, Value.MovedM),8:0.0} {V(r, Value.Pending),7:0} {V(r, Value.Drawn),6:0}  {string.Join(", ", biggest)}");
        }
        text.AppendLine();

        text.AppendLine("== memory every 10 s ==");
        foreach (var line in _memoryTimeline)
            text.AppendLine(line);
        SampleMemory(true);
        Add($"at the end: managed {_managed:0} MB, GC committed {_committed:0} MB, private {_private:0} MB, working set {Environment.WorkingSet >> 20} MB, video used {_videoUsed:0} MB");
        return text.ToString();
    }

    private string Csv()
    {
        int count = Math.Min(_frames, MaxFrames);
        var text = new StringBuilder();
        var columns = new List<string> { "frame" };
        columns.AddRange(Enum.GetValues<Phase>().Select(p => "cpu_" + p));
        columns.AddRange(Enum.GetValues<Part>().Select(p => "cpu_" + p));
        columns.AddRange(Enum.GetValues<Phase>().Select(p => "gpu_" + p));
        columns.AddRange(Enum.GetValues<Part>().Select(p => "gpu_" + p));
        columns.AddRange(Enum.GetValues<Value>().Select(v => v.ToString()));
        text.AppendLine(string.Join(';', columns));
        for (int f = _frames - count; f < _frames; f++)
        {
            int row = Row(f);
            text.Append(f);
            for (int i = 0; i < Stride; i++)
            {
                text.Append(';');
                float v = _data[row + i];
                if (!float.IsNaN(v))
                    text.Append(v.ToString("0.###", CultureInfo.InvariantCulture));
            }
            text.AppendLine();
        }
        return text.ToString();
    }

    public void Write()
    {
        try
        {
            File.WriteAllText(_path, Summary());
            File.WriteAllText(Path.ChangeExtension(_path, ".csv"), Csv());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A measuring aid only.
        }
    }

    public void Dispose()
    {
        foreach (var frame in _gpu)
            frame.Dispose();
        _gpu = [];
        _adapter?.Dispose();
        _adapter = null;
    }
}
