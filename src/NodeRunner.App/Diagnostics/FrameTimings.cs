using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NodeRunner.App.Diagnostics;

// Time spent in each part of a frame on the CPU, recorded while the NODERUNNER_FRAME_STATS environment variable names a
// file: a summary (median, 95th and 99th percentiles, allocations, collections) is written there when NodeRunner closes.
// Off, it costs one null check per mark.
internal sealed class FrameTimings
{
    public enum Phase { Input, Interface, Viewers, Picking, World, Overlay, Present, Requests }

    private const int MaxFrames = 1 << 17;
    private static readonly int PhaseCount = Enum.GetValues<Phase>().Length;

    private readonly string _path;
    private readonly float[] _phases = new float[MaxFrames * PhaseCount];
    private readonly float[] _intervals = new float[MaxFrames];
    private readonly float[] _allocated = new float[MaxFrames];
    private readonly int[] _collectionsAtStart = new int[3];
    private readonly long _started = Stopwatch.GetTimestamp();
    private int _frames;
    private long _frameStart, _mark, _bytesAtStart, _previousStart;

    private FrameTimings(string path)
    {
        _path = path;
        for (int g = 0; g < 3; g++)
            _collectionsAtStart[g] = GC.CollectionCount(g);
    }

    public static FrameTimings? FromEnvironment() =>
        Environment.GetEnvironmentVariable("NODERUNNER_FRAME_STATS") is { Length: > 0 } path ? new FrameTimings(path) : null;

    public int Frames => _frames;

    public void Begin()
    {
        _frameStart = _mark = Stopwatch.GetTimestamp();
        _bytesAtStart = GC.GetAllocatedBytesForCurrentThread();
    }

    // The phase that has just ended.
    public void Mark(Phase phase)
    {
        long now = Stopwatch.GetTimestamp();
        int slot = _frames % MaxFrames;
        _phases[slot * PhaseCount + (int)phase] += (float)Stopwatch.GetElapsedTime(_mark, now).TotalMilliseconds;
        _mark = now;
    }

    public void End()
    {
        int slot = _frames % MaxFrames;
        _intervals[slot] = _previousStart == 0 ? float.NaN : (float)Stopwatch.GetElapsedTime(_previousStart, _frameStart).TotalMilliseconds;
        _allocated[slot] = GC.GetAllocatedBytesForCurrentThread() - _bytesAtStart;
        _previousStart = _frameStart;
        _frames++;
        if (_frames % MaxFrames is var next && _frames >= MaxFrames)
            Array.Clear(_phases, next * PhaseCount, PhaseCount);
    }

    public string Summary()
    {
        int count = Math.Min(_frames, MaxFrames);
        var text = new StringBuilder();
        var culture = CultureInfo.InvariantCulture;
        text.AppendLine(culture, $"frames {_frames} (last {count} kept), {Stopwatch.GetElapsedTime(_started).TotalSeconds:0.0} s");
        text.AppendLine("part        p50 ms   p95 ms   p99 ms   max ms   mean ms");
        void Line(string name, IEnumerable<float> values)
        {
            var sorted = values.Where(v => !float.IsNaN(v)).Order().ToArray();
            if (sorted.Length == 0)
                return;
            float At(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
            text.AppendLine(culture, $"{name,-10} {At(0.5),8:0.000} {At(0.95),8:0.000} {At(0.99),8:0.000} {sorted[^1],8:0.000} {sorted.Average(),9:0.000}");
        }
        for (int p = 0; p < PhaseCount; p++)
            Line(((Phase)p).ToString(), Enumerable.Range(0, count).Select(f => _phases[f * PhaseCount + p]));
        Line("cpu total", Enumerable.Range(0, count).Select(f => Enumerable.Range(0, PhaseCount).Sum(p => _phases[f * PhaseCount + p])));
        Line("interval", _intervals.Take(count));
        Line("alloc Ko", _allocated.Take(count).Select(b => b / 1024f));
        text.AppendLine(culture, $"collections gen0 {GC.CollectionCount(0) - _collectionsAtStart[0]}, gen1 {GC.CollectionCount(1) - _collectionsAtStart[1]}, gen2 {GC.CollectionCount(2) - _collectionsAtStart[2]}");
        text.AppendLine(culture, $"managed heap {GC.GetTotalMemory(false) >> 20} MB, working set {Environment.WorkingSet >> 20} MB");
        return text.ToString();
    }

    public void Write()
    {
        try
        {
            File.WriteAllText(_path, Summary());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A measuring aid only.
        }
    }
}
