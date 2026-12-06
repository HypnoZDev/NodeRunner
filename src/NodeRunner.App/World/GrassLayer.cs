using System.Collections.Concurrent;
using System.Numerics;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// The game's grass around the camera (GTA V): the grass maps near enough are read in the background, their tufts sent to
// the GPU as the files store them, and each batch drawn as one model repeated (ModelRenderer.DrawGrass).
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

    private sealed record LoadedFile(MapData Map, int Generation, List<LoadedBatch> Batches, string? Error)
    {
        public void Dispose()
        {
            foreach (var batch in Batches)
                batch.Instances.Dispose();
        }
    }

    private MapLibrary? _library;
    private int _libraryStructure = -1;
    private List<MapData> _grassMaps = [];
    private int _generation;
    private Vector3 _builtCenter = new(float.NaN);
    private readonly Dictionary<MapData, LoadedFile> _loaded = [];
    private readonly HashSet<MapData> _queued = [];
    private readonly Queue<MapData> _queue = new();
    private readonly ConcurrentQueue<LoadedFile> _results = new();
    private readonly HashSet<string> _errorSet = [];
    private Task? _loading;
    private readonly CancellationTokenSource _stop = new();

    public int LoadedTufts { get; private set; }
    public int DrawnTufts { get; private set; }
    public long DrawnTriangles { get; private set; }
    public long GpuBytes { get; private set; }
    public List<string> Errors { get; } = [];

    public void Update(WorldLoader world, ModelRenderer renderer, Vector3 camera, bool enabled)
    {
        var library = world.Maps;
        if (library != _library)
        {
            Clear();
            _library = library;
            _libraryStructure = -1;
        }
        TakeResults();
        if (library is null || world.Content is not { } content || !enabled)
        {
            if (!enabled && _loaded.Count > 0)
                Clear();
            return;
        }

        if (library.StructureVersion != _libraryStructure)
        {
            _libraryStructure = library.StructureVersion;
            // Only the game's files: the grass of a map made in NodeRunner is not read yet.
            _grassMaps = library.Maps.Where(m => m.HasGrass && !m.IsCustom && m.FilePath is not null).ToList();
            _builtCenter = new Vector3(float.NaN);
        }

        if (float.IsNaN(_builtCenter.X) || Vector3.Distance(camera, _builtCenter) > RebuildDistance)
        {
            _builtCenter = camera;
            ChooseFiles(camera);
        }

        if (_loading is null or { IsCompleted: true } && _queue.Count > 0)
        {
            var map = _queue.Dequeue();
            int generation = _generation;
            _loading = Task.Run(() => _results.Enqueue(Load(map, content, renderer, generation)));
        }
    }

    // Files near enough are queued (nearest first), those far behind released.
    private void ChooseFiles(Vector3 camera)
    {
        foreach (var (map, file) in _loaded.ToList())
        {
            if (Distance(map, camera) > Reach + KeepMargin)
            {
                Release(file);
                _loaded.Remove(map);
            }
        }
        _queue.Clear();
        foreach (var map in _grassMaps.Where(m => !_loaded.ContainsKey(m) && Distance(m, camera) <= Reach + TuftMargin)
                     .OrderBy(m => Distance(m, camera)))
        {
            _queue.Enqueue(map);
        }
        _queued.Clear();
        _queued.UnionWith(_queue);
    }

    // Horizontal distance from the camera to the map's box (0 inside).
    private static float Distance(MapData map, Vector3 camera)
    {
        var min = map.EntitiesExtentsMin;
        var max = map.EntitiesExtentsMax;
        var nearest = Vector3.Clamp(camera, min, max);
        return Vector3.Distance(nearest, camera);
    }

    private LoadedFile Load(MapData map, GameContent content, ModelRenderer renderer, int generation)
    {
        var batches = new List<LoadedBatch>();
        try
        {
            if (_stop.IsCancellationRequested || generation != Volatile.Read(ref _generation))
                return new LoadedFile(map, generation, batches, null);
            if (content.ReadFile(map.FilePath!) is not { } data || content.GetResourceHeader(map.FilePath!) is not { } header)
                return new LoadedFile(map, generation, batches, $"{Path.GetFileName(map.FilePath)} : {L("fichier introuvable")}");
            foreach (var batch in YmapGrass.Read(data, header))
            {
                if (_stop.IsCancellationRequested)
                    break;
                if (renderer.UploadGrass(batch.Instances) is not { } instances)
                    continue;
                var center = (batch.Min + batch.Max) / 2f;
                batches.Add(new LoadedBatch(batch, instances, center, Vector3.Distance(batch.Min, batch.Max) / 2f + TuftMargin));
            }
            return new LoadedFile(map, generation, batches, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var batch in batches)
                batch.Instances.Dispose();
            if (ex is not (InvalidDataException or IOException or ObjectDisposedException))
                Diagnostics.ErrorLog.Add(L($"Herbe {Path.GetFileName(map.FilePath)}"), ex);
            return new LoadedFile(map, generation, [], $"{Path.GetFileName(map.FilePath)} : {ex.Message}");
        }
    }

    private void TakeResults()
    {
        while (_results.TryDequeue(out var file))
        {
            if (file.Generation != _generation || !_queued.Contains(file.Map) && Distance(file.Map, _builtCenter) > Reach + KeepMargin
                || _loaded.ContainsKey(file.Map))
            {
                file.Dispose();
                continue;
            }
            if (file.Error is { } error && _errorSet.Add(error))
                Errors.Add(error);
            _loaded[file.Map] = file;
            foreach (var batch in file.Batches)
            {
                LoadedTufts += batch.Instances.Count;
                GpuBytes += batch.Instances.ByteSize;
            }
        }
    }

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

    private void Release(LoadedFile file)
    {
        foreach (var batch in file.Batches)
        {
            LoadedTufts -= batch.Instances.Count;
            GpuBytes -= batch.Instances.ByteSize;
        }
        file.Dispose();
    }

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
        LoadedTufts = 0;
        DrawnTufts = 0;
        DrawnTriangles = 0;
        GpuBytes = 0;
        _builtCenter = new Vector3(float.NaN);
        Errors.Clear();
        _errorSet.Clear();
    }

    // Waits for the file being read (it uses the archives and the renderer), then releases everything.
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
