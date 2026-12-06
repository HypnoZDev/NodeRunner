using System.Collections.Concurrent;
using System.Numerics;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// The game's grass around the camera (GTA V): the grass maps near enough are read in the background, their tufts sent to
// the GPU as the files store them, and each batch drawn as one model repeated (ModelRenderer.DrawGrass). The project's
// grass changes (GrassEdits) are drawn over them: a changed file shows its batches with the changes, and the project's
// own grass file its painted tufts.
internal sealed class GrassLayer : IDisposable
{
    public const string LayerName = "Grass";

    // Farthest a tuft is drawn in the game's files (lodDist of the batches).
    public const float Reach = 100f;

    private const float RebuildDistance = 15f;
    private const float KeepMargin = 60f;

    // Room left around a batch's box for the tufts' own size.
    private const float TuftMargin = 3f;

    private sealed record LoadedBatch(GrassBatch Batch, GrassInstances Instances, Vector3 Center, float Radius);

    // A grass file: its key (game path, or GrassEdits.ProjectFile) and box.
    private readonly record struct GrassFile(string Key, Vector3 Min, Vector3 Max);

    // Original: the game file's batches (none for the project's own file); Batches: as drawn, with the changes of
    // revision Revision.
    private sealed class LoadedFile(string key, int generation, List<GrassBatch> original, string? error)
    {
        public string Key { get; } = key;
        public int Generation { get; } = generation;
        public List<GrassBatch> Original { get; } = original;
        public string? Error { get; } = error;
        public List<LoadedBatch> Batches { get; set; } = [];
        public int Revision { get; set; } = -1;

        public void Dispose()
        {
            foreach (var batch in Batches)
                batch.Instances.Dispose();
            Batches = [];
        }
    }

    private MapLibrary? _library;
    private int _libraryStructure = -1;
    private int _editsShape = -1;
    private List<GrassFile> _files = [];
    private int _generation;
    private Vector3 _builtCenter = new(float.NaN);
    private readonly Dictionary<string, LoadedFile> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _queue = new();
    private readonly ConcurrentQueue<LoadedFile> _results = new();
    private readonly HashSet<string> _errorSet = [];
    private Task? _loading;
    private readonly CancellationTokenSource _stop = new();

    // Kinds of tufts met in the files read (the brush offers them), with the mean colour of their ground.
    private readonly Dictionary<uint, (GrassKind Kind, Vector3 Color, long Count)> _kinds = [];

    public int LoadedTufts => _loaded.Values.Sum(f => f.Batches.Sum(b => b.Instances.Count));
    public int DrawnTufts { get; private set; }
    public long DrawnTriangles { get; private set; }
    public long GpuBytes => _loaded.Values.Sum(f => f.Batches.Sum(b => b.Instances.ByteSize));
    public List<string> Errors { get; } = [];

    public IReadOnlyDictionary<uint, (GrassKind Kind, Vector3 Color, long Count)> Kinds => _kinds;

    public void Update(WorldLoader world, ModelRenderer renderer, Vector3 camera, bool enabled, GrassEdits edits)
    {
        var library = world.Maps;
        if (library != _library)
        {
            Clear();
            _library = library;
            _libraryStructure = -1;
        }
        TakeResults(renderer, edits);
        if (library is null || world.Content is not { } content || !enabled)
        {
            if (!enabled && _loaded.Count > 0)
                Clear();
            return;
        }

        // Painted tufts may reach beyond a file's box, and the project's own file comes and goes.
        int shape = HashCode.Combine(edits.Files.Count, edits.Has(GrassEdits.ProjectFile) ? edits.RevisionOf(GrassEdits.ProjectFile) : 0,
            edits.Files.Sum(f => edits.RevisionOf(f)));
        if (library.StructureVersion != _libraryStructure || shape != _editsShape)
        {
            _libraryStructure = library.StructureVersion;
            _editsShape = shape;
            _files = Files(library, edits);
            _builtCenter = new Vector3(float.NaN);
        }

        if (float.IsNaN(_builtCenter.X) || Vector3.Distance(camera, _builtCenter) > RebuildDistance)
        {
            _builtCenter = camera;
            ChooseFiles(camera);
        }

        foreach (var file in _loaded.Values)
        {
            if (file.Revision != edits.RevisionOf(file.Key))
                Upload(file, renderer, edits);
        }

        if (_loading is null or { IsCompleted: true } && _queue.Count > 0)
        {
            string key = _queue.Dequeue();
            int generation = _generation;
            _loading = Task.Run(() => _results.Enqueue(Load(key, content, renderer, generation)));
        }
    }

    // The game's grass files (only those: the grass of a map made in NodeRunner is not read), boxes grown to the tufts
    // painted in them, and the project's own file.
    private static List<GrassFile> Files(MapLibrary library, GrassEdits edits)
    {
        var files = new List<GrassFile>();
        foreach (var map in library.Maps)
        {
            if (!map.HasGrass || map.IsCustom || map.FilePath is not { } path)
                continue;
            var (min, max) = (map.EntitiesExtentsMin, map.EntitiesExtentsMax);
            foreach (var tuft in edits.AddedIn(path))
            {
                min = Vector3.Min(min, tuft.Position);
                max = Vector3.Max(max, tuft.Position);
            }
            files.Add(new GrassFile(path, min, max));
        }
        if (edits.Has(GrassEdits.ProjectFile))
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var tuft in edits.AddedIn(GrassEdits.ProjectFile))
            {
                min = Vector3.Min(min, tuft.Position);
                max = Vector3.Max(max, tuft.Position);
            }
            if (min.X <= max.X)
                files.Add(new GrassFile(GrassEdits.ProjectFile, min, max));
        }
        return files;
    }

    // Files near enough are queued (nearest first), those far behind released.
    private void ChooseFiles(Vector3 camera)
    {
        var boxes = _files.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, file) in _loaded.ToList())
        {
            if (!boxes.TryGetValue(key, out var box) || Distance(box, camera) > Reach + KeepMargin)
            {
                Release(file);
                _loaded.Remove(key);
            }
        }
        _queue.Clear();
        foreach (var file in _files.Where(f => !_loaded.ContainsKey(f.Key) && Distance(f, camera) <= Reach + TuftMargin)
                     .OrderBy(f => Distance(f, camera)))
        {
            _queue.Enqueue(file.Key);
        }
        _queued.Clear();
        _queued.UnionWith(_queue);
    }

    // Distance from the camera to the file's box (0 inside).
    private static float Distance(GrassFile file, Vector3 camera) => Vector3.Distance(Vector3.Clamp(camera, file.Min, file.Max), camera);

    // Read and sent to the GPU as the game has it (the changes are applied on the drawing thread, reusing these copies).
    private LoadedFile Load(string key, GameContent content, ModelRenderer renderer, int generation)
    {
        LoadedFile? loaded = null;
        try
        {
            if (_stop.IsCancellationRequested || generation != Volatile.Read(ref _generation) || key == GrassEdits.ProjectFile)
                return new LoadedFile(key, generation, [], null);
            if (content.ReadFile(key) is not { } data || content.GetResourceHeader(key) is not { } header)
                return new LoadedFile(key, generation, [], $"{Path.GetFileName(key)} : {L("fichier introuvable")}");
            loaded = new LoadedFile(key, generation, YmapGrass.Read(data, header), null);
            var batches = new List<LoadedBatch>();
            loaded.Batches = batches;
            foreach (var batch in loaded.Original)
            {
                if (_stop.IsCancellationRequested)
                    break;
                if (renderer.UploadGrass(batch.Instances) is { } instances)
                    batches.Add(Loaded(batch, instances));
            }
            return loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loaded?.Dispose();
            if (ex is not (InvalidDataException or IOException or ObjectDisposedException))
                Diagnostics.ErrorLog.Add(L($"Herbe {Path.GetFileName(key)}"), ex);
            return new LoadedFile(key, generation, [], $"{Path.GetFileName(key)} : {ex.Message}");
        }
    }

    private void TakeResults(ModelRenderer renderer, GrassEdits edits)
    {
        while (_results.TryDequeue(out var file))
        {
            if (file.Generation != _generation || !_queued.Contains(file.Key) || _loaded.ContainsKey(file.Key))
            {
                file.Dispose();
                continue;
            }
            if (file.Error is { } error && _errorSet.Add(error))
                Errors.Add(error);
            foreach (var batch in file.Original)
                Learn(batch);
            _loaded[file.Key] = file;
            Upload(file, renderer, edits);
        }
    }

    // The file's batches with its changes sent to the GPU; batches the changes leave as they were keep their copy.
    private void Upload(LoadedFile file, ModelRenderer renderer, GrassEdits edits)
    {
        var before = file.Batches.ToDictionary(b => b.Batch, ReferenceEqualityComparer.Instance);
        var batches = new List<LoadedBatch>();
        foreach (var batch in edits.Apply(file.Key, file.Original))
        {
            if (before.Remove(batch, out var kept))
            {
                batches.Add(kept);
                continue;
            }
            if (renderer.UploadGrass(batch.Instances) is { } instances)
                batches.Add(Loaded(batch, instances));
        }
        foreach (var gone in before.Values)
            gone.Instances.Dispose();
        file.Batches = batches;
        file.Revision = edits.RevisionOf(file.Key);
    }

    private static LoadedBatch Loaded(GrassBatch batch, GrassInstances instances) =>
        new(batch, instances, (batch.Min + batch.Max) / 2f, Vector3.Distance(batch.Min, batch.Max) / 2f + TuftMargin);

    private void Learn(GrassBatch batch)
    {
        // Mean colour of a few tufts of the batch (RGB bytes 8 to 10).
        var sum = Vector3.Zero;
        int n = Math.Min(batch.Count, 32);
        for (int i = 0; i < n; i++)
        {
            var t = batch.Instances.AsSpan(i * GrassBatch.InstanceSize + 8);
            sum += new Vector3(t[0], t[1], t[2]) / 255f;
        }
        if (n == 0)
            return;
        var (kind, color, count) = _kinds.GetValueOrDefault(batch.ArchetypeHash, (GrassKind.Of(batch), Vector3.Zero, 0L));
        _kinds[batch.ArchetypeHash] = (kind, (color * count + sum) / (count + n), count + n);
    }

    // Tufts of the game's files read, near a point (within radius horizontally, and of its height), that the changes
    // have not taken away: their file, batch and number.
    public IEnumerable<(string File, long Reference, Vector3 Position)> OriginalTuftsNear(Vector3 center, float radius, GrassEdits edits)
    {
        float r2 = radius * radius;
        foreach (var file in _loaded.Values)
        {
            for (int b = 0; b < file.Original.Count; b++)
            {
                var batch = file.Original[b];
                var nearest = Vector3.Clamp(center, batch.Min, batch.Max);
                if (Vector2.DistanceSquared(new Vector2(nearest.X, nearest.Y), new Vector2(center.X, center.Y)) > r2
                    || MathF.Abs(nearest.Z - center.Z) > radius + 2f)
                    continue;
                for (int i = 0; i < batch.Count; i++)
                {
                    var p = batch.Position(i);
                    if (Vector2.DistanceSquared(new Vector2(p.X, p.Y), new Vector2(center.X, center.Y)) > r2 || MathF.Abs(p.Z - center.Z) > radius + 2f)
                        continue;
                    long reference = GrassEdits.Ref(b, i);
                    if (!edits.IsRemoved(file.Key, reference))
                        yield return (file.Key, reference, p);
                }
            }
        }
    }

    // The grass files read whose box holds the point horizontally (the brush paints into the first), nearest centre first.
    public IEnumerable<string> FilesAt(Vector3 point) => _files
        .Where(f => f.Key != GrassEdits.ProjectFile && point.X >= f.Min.X && point.X <= f.Max.X && point.Y >= f.Min.Y && point.Y <= f.Max.Y)
        .OrderBy(f => Vector2.Distance(new Vector2((f.Min.X + f.Max.X) / 2, (f.Min.Y + f.Max.Y) / 2), new Vector2(point.X, point.Y)))
        .Select(f => f.Key);

    // Keys of the files read near a point (to look for painted tufts there).
    public IEnumerable<string> FilesNear(Vector3 point, float radius) =>
        _files.Where(f => Distance(f, point) <= radius + TuftMargin).Select(f => f.Key);

    // In the solid pass of the models (after them): each batch within its distance and in view.
    public void Draw(ModelRenderer renderer, ModelLayer models, Matrix4x4 viewProjection, Vector3 camera)
    {
        var frustum = new Frustum(viewProjection);
        int drawn = 0;
        long triangles = 0;
        foreach (var file in _loaded.Values)
        {
            foreach (var loaded in file.Batches)
            {
                var batch = loaded.Batch;
                float nearest = Vector3.Distance(Vector3.Clamp(camera, batch.Min, batch.Max), camera);
                if (nearest > batch.LodDistance
                    || !frustum.Intersects(loaded.Center, loaded.Radius)
                    || models.SharedModel(batch.ArchetypeHash) is not { } model)
                    continue;
                int count = (int)MathF.Ceiling(loaded.Instances.Count * batch.KeptAt(nearest));
                renderer.DrawGrass(model, loaded.Instances, batch.Min, batch.Max - batch.Min, batch.ScaleRange, batch.OrientToTerrain,
                    batch.LodDistance, batch.FadeStart, batch.InstanceFadeRange, count, viewProjection);
                drawn += count;
                triangles += (long)count * model.TriangleCount;
            }
        }
        DrawnTufts = drawn;
        DrawnTriangles = triangles;
    }

    private static void Release(LoadedFile file) => file.Dispose();

    private void Clear()
    {
        _generation++;
        foreach (var file in _loaded.Values)
            file.Dispose();
        _loaded.Clear();
        _queue.Clear();
        _queued.Clear();
        while (_results.TryDequeue(out var file))
            file.Dispose();
        DrawnTufts = 0;
        DrawnTriangles = 0;
        _builtCenter = new Vector3(float.NaN);
        Errors.Clear();
        _errorSet.Clear();
    }

    // Waits for the file being read (it uses the archives), then releases everything.
    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _loading?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Its error was already handled.
        }
        Clear();
        _stop.Dispose();
    }
}
