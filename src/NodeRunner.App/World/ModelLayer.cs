using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Channels;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// Draws the real 3D models of the map, following the game's level-of-detail tree: detailed objects up close,
// simplified district models (LOD, SLOD) far away, so the whole map is visible.
internal sealed class ModelLayer : IDisposable
{
    public const string LayerName = "Models";
    public const float MinDistanceMultiplier = 0.25f;
    public const float MaxDistanceMultiplier = 4f;

    private const float RebuildDistance = 15f;
    private const int MaxPendingReads = 32;
    // Requests waiting in the queue, those no longer wanted included (each thread skips them quickly).
    private const int MaxQueuedRequests = 256;
    // Closing waits this long for the reading threads to finish the model in hand.
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);
    private const int MaxUploadsPerFrame = 64;
    private const double UnusedModelLifetime = 15.0;
    // Over the video memory budget: models out of the list to draw are released sooner.
    private const double UnusedModelLifetimeLowMemory = 2.0;
    private const int RecentFileCacheSize = 24;

    private readonly Dictionary<ModelLocation, ModelSlot> _slots = new();
    private readonly List<ModelSlot> _toRelease = new();
    private int _pendingCount;
    private int _loadedCount;
    private readonly Dictionary<TextureKey, SharedTexture> _textures = new();
    // Keys of _textures, read by the reading threads (a texture already on the GPU is not read again).
    private readonly ConcurrentDictionary<TextureKey, byte> _texturesOnGpu = new();
    private readonly Channel<(ModelSlot Slot, int Ticket, int Generation, Vector3 BoundsMin, Vector3 BoundsMax)> _requests =
        Channel.CreateUnbounded<(ModelSlot, int, int, Vector3, Vector3)>();
    private readonly Task[] _readers;
    private readonly ConcurrentQueue<LoadedModel> _results = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private volatile int _generation;
    private volatile IModelReader? _reader;
    private volatile TextureResolver? _resolver;
    private volatile ModelRenderer? _renderer;
    private long _gpuBytes;
    private MapLibrary? _library;
    private ModelCatalog? _catalog;
    private List<VisibleEntity> _visible = new();
    // Positions in _visible, biggest on screen first: the order models are asked for.
    private int[] _requestOrder = [];
    private Task<(List<VisibleEntity> Visible, int[] RequestOrder)>? _building;
    private Vector2 _builtCenter = new(float.NaN);
    private float _builtMultiplier;
    private int _builtStructure = -1; // MapLibrary.StructureVersion: objects deleted or brought back since.
    private float _builtAltitude;
    private int _builtHour = -1;
    private double _lastEviction;
    private Frustum? _lastFrustum;
    private volatile RecentFileCache<IReadOnlyDictionary<uint, ModelData>> _recentFiles = new(RecentFileCacheSize);

    public ModelLayer()
    {
        // A few reading threads, leaving cores for drawing and the other layers; half of them on a big processor.
        int threads = Environment.ProcessorCount >= 12 ? Math.Min(Environment.ProcessorCount / 2, 8) : Math.Clamp(Environment.ProcessorCount / 3, 2, 4);
        _readers = new Task[threads];
        for (int i = 0; i < threads; i++)
            _readers[i] = Task.Run(ReadModelsInBackground);
    }

    // Tests: called by a reading thread once a model is on the GPU, before it is handed over, and the results thrown
    // away there (their map or their request was no longer current).
    internal Action<ModelLocation>? Prepared { get; init; }
    internal int DroppedResults => _droppedResults;
    private int _droppedResults;

    // The state of a model file, shared by the objects using it: each keeps its slot, so drawing looks nothing up.
    private sealed class ModelSlot(ModelLocation location)
    {
        public ModelLocation Location { get; } = location;

        // Read and on the GPU; Model stays null if the file has none (remembered, so it is not asked for again).
        public bool Loaded;
        public GpuModel? Model;
        public TextureKey[] Textures = [];

        // Asked from the reading threads, not arrived yet.
        public bool Pending;

        // Number of the current request: a reading thread skips an older one (no longer wanted).
        public int Ticket;

        // No longer in _slots: an object still holding it takes the current one.
        public bool Released;
        public double LastUsed;
    }

    // An object to draw: where (computed for Revision of the entity), which model, its bounding sphere in the world
    // (for culling), and the lower-detail object to show while its model is not loaded yet.
    private sealed record VisibleEntity(
        MapEntity Entity, int Revision, Matrix4x4 Transform, ModelLocation Location, Vector3 SphereCenter, float SphereRadius)
    {
        public VisibleEntity? Fallback { get; init; }

        // Set on the drawing thread (see SlotOf).
        public ModelSlot? Slot { get; set; }

        public bool IsCurrent => Revision == Entity.Revision && (Fallback?.IsCurrent ?? true);
    }

    // An object drawn in the last frame (kept to find the one under the mouse).
    private readonly record struct DrawnEntity(MapEntity Entity, GpuModel Model, Matrix4x4 Transform, Vector3 Tint);

    private static readonly Vector3 SelectedTint = new(1.7f, 1.35f, 0.6f);

    private readonly List<DrawnEntity> _drawn = new();
    private readonly HashSet<MapEntity> _fallbacksDrawn = new();
    private readonly HashSet<MapEntity> _rayFallbacks = new();
    private (RayTracedReflections? Rays, Vector3 Camera, double Time,
        (int Casters, int Streamed, int Structure, int Doors, IReadOnlySet<MapEntity>? Hidden, int HiddenCount) Stamp, int Ready) _rayList =
        (null, default, double.NegativeInfinity, default, -1);
    private readonly HashSet<MapEntity> _selectedSet = new();

    // A model read and put on the GPU by a background thread (null if the file has none), with the texture of each
    // mesh; Created: the textures it put on the GPU (those not there yet).
    private sealed record LoadedModel(ModelLocation Location, int Generation, PreparedModel? Model, TextureKey?[][] Textures,
        Dictionary<TextureKey, GpuTexture?> Created, List<string> Errors)
    {
        public void Dispose()
        {
            Model?.Dispose();
            foreach (var texture in Created.Values)
                texture?.Dispose();
        }
    }

    // A texture on the GPU (null if its format is not supported) and the number of loaded models using it.
    private sealed class SharedTexture(GpuTexture? texture)
    {
        public GpuTexture? Texture { get; } = texture;
        public int Users { get; set; }
    }

    public int NearbyObjectCount => _visible.Count;
    public int DrawnObjectCount { get; private set; }
    public long DrawnTriangleCount { get; private set; }
    // Objects in view drawn with nothing at all at the last frame (neither their model nor their parent's yet), and
    // the sum of their apparent size (radius / distance): the holes seen while models load.
    public int HoleCount { get; private set; }
    public float HoleSize { get; private set; }
    public int LoadedModelCount => _loadedCount;
    public int LoadedTextureCount => _textures.Count;
    public int PendingModelCount => _pendingCount;
    public long GpuBytes => _gpuBytes;

    // Video memory the models may use (bytes, asked about once a second), null = no limit.
    public Func<long>? MemoryBudget { get; set; }

    public long MemoryLimit { get; private set; } = long.MaxValue;

    public List<string> Errors { get; } = new();

    // Models loaded with their relief and shine textures (more memory); changing it loads them all again.
    public bool SurfaceDetail
    {
        get => _surfaces;
        set
        {
            if (value == _surfaces)
                return;
            _surfaces = value;
            Clear();
        }
    }

    private volatile bool _surfaces;

    // Models loaded with their positions and triangles for the ray-traced reflections; turning it on loads them all
    // again.
    public bool RayGeometry
    {
        get => _rayGeometry;
        set
        {
            if (value == _rayGeometry)
                return;
            _rayGeometry = value;
            if (value)
            {
                Clear();
                return;
            }
            foreach (var slot in _slots.Values)
            {
                slot.Model?.DropRayGeometry();
            }
        }
    }

    private volatile bool _rayGeometry;

    private static readonly Vector4 ProtectedColor = new(1f, 0.55f, 0.12f, 0.45f);

    // Stand-in for a locked model: its archetype's box, orange and see-through (the objects inside stay visible).
    private static ModelData ProtectedBox(uint nameHash, Vector3 min, Vector3 max)
    {
        if (!(max.X > min.X && max.Y > min.Y && max.Z > min.Z))
            (min, max) = (new Vector3(-0.5f), new Vector3(0.5f));
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<ushort>();
        void Face(Vector3 normal, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            ushort first = (ushort)positions.Count;
            positions.AddRange([a, b, c, d]);
            normals.AddRange([normal, normal, normal, normal]);
            indices.AddRange([first, (ushort)(first + 1), (ushort)(first + 2), first, (ushort)(first + 2), (ushort)(first + 3)]);
        }
        Vector3 P(float x, float y, float z) => new(x == 0 ? min.X : max.X, y == 0 ? min.Y : max.Y, z == 0 ? min.Z : max.Z);
        Face(-Vector3.UnitX, P(0, 0, 0), P(0, 0, 1), P(0, 1, 1), P(0, 1, 0));
        Face(Vector3.UnitX, P(1, 0, 0), P(1, 1, 0), P(1, 1, 1), P(1, 0, 1));
        Face(-Vector3.UnitY, P(0, 0, 0), P(1, 0, 0), P(1, 0, 1), P(0, 0, 1));
        Face(Vector3.UnitY, P(0, 1, 0), P(0, 1, 1), P(1, 1, 1), P(1, 1, 0));
        Face(-Vector3.UnitZ, P(0, 0, 0), P(0, 1, 0), P(1, 1, 0), P(1, 0, 0));
        Face(Vector3.UnitZ, P(0, 0, 1), P(1, 0, 1), P(1, 1, 1), P(0, 1, 1));
        return new ModelData
        {
            NameHash = nameHash,
            BoundsMin = min,
            BoundsMax = max,
            Meshes =
            [
                new ModelMesh
                {
                    Positions = positions.ToArray(),
                    Normals = normals.ToArray(),
                    TexCoords = new Vector2[positions.Count],
                    Colors = Enumerable.Repeat(ProtectedColor, positions.Count).ToArray(),
                    Indices = indices.ToArray(),
                    BlendMode = MeshBlendMode.Translucent,
                    VertexColored = true,
                },
            ],
        };
    }
    private readonly HashSet<string> _errorSet = new();

    public void Update(WorldLoader loader, ModelRenderer renderer, Vector3 cameraPosition, float distanceMultiplier, int hour, bool enabled)
    {
        var (maps, models, reader, textures, textureReader) = loader.ModelSources();
        Update(maps, models, reader,
            () => textures is not null && textureReader is not null ? new TextureResolver(textures, textureReader) : null,
            renderer, cameraPosition, distanceMultiplier, hour, enabled);
    }

    // Models of another map (GTA IV): its objects, model files and reader, and the textures if any.
    public void Update(MapLibrary? maps, ModelCatalog? models, IModelReader? reader, Func<TextureResolver?> textures,
        ModelRenderer renderer, Vector3 cameraPosition, float distanceMultiplier, int hour, bool enabled)
    {
        if (maps != _library || models != _catalog)
        {
            Clear();
            _library = maps;
            _catalog = models;
            _reader = reader;
            _resolver = textures();
        }
        _renderer = renderer;
        if (_library is null || _catalog is null)
            return;

        if (_building is { IsCompleted: true } finished)
        {
            _building = null;
            if (finished.IsCompletedSuccessfully)
            {
                (_visible, _requestOrder) = finished.Result;
                _streamedVersion++;
                DropUnwantedRequests();
            }
            else
            {
                Diagnostics.ErrorLog.Add(L("Objets à afficher"), finished.Exception!.GetBaseException());
                _builtCenter = new Vector2(float.NaN); // Computed again at the next frame.
            }
        }

        var center = new Vector2(cameraPosition.X, cameraPosition.Y);
        bool moved = float.IsNaN(_builtCenter.X)
            || Vector2.Distance(center, _builtCenter) > RebuildDistance
            || MathF.Abs(cameraPosition.Z - _builtAltitude) > RebuildDistance;
        if (enabled && _building is null
            && (moved || MathF.Abs(distanceMultiplier - _builtMultiplier) > 0.01f || _library.StructureVersion != _builtStructure
                || hour != _builtHour))
        {
            var (library, catalog, position) = (_library, _catalog, cameraPosition);
            _builtStructure = library.StructureVersion;
            _builtCenter = center;
            _builtAltitude = cameraPosition.Z;
            _builtMultiplier = distanceMultiplier;
            _builtHour = hour;
            _building = Task.Run(() => FindVisible(library, catalog, position, distanceMultiplier, hour));
        }

        if (enabled)
            RequestModels();
        UploadArrivedModels(renderer);
        EvictUnusedModels(enabled);
    }

    // Share of the models around the camera already on the GPU (0 to 1), while no frame is drawn yet (start-up
    // screen): they are marked used, so they are not released before the first frame.
    public float PreloadProgress()
    {
        if (_library is null || _building is not null || float.IsNaN(_builtCenter.X))
            return 0f;
        if (_visible.Count == 0)
            return 1f;
        double now = _clock.Elapsed.TotalSeconds;
        int loaded = 0;
        foreach (var entity in _visible)
        {
            var slot = SlotOf(entity, now);
            slot.LastUsed = now;
            if (slot.Loaded)
                loaded++;
        }
        return (float)loaded / _visible.Count;
    }

    private ModelSlot SlotOf(VisibleEntity entity, double now)
    {
        if (entity.Slot is { Released: false } slot)
            return slot;
        return entity.Slot = SlotAt(entity.Location, now);
    }

    private ModelSlot SlotAt(ModelLocation location, double now)
    {
        if (!_slots.TryGetValue(location, out var slot))
            _slots[location] = slot = new ModelSlot(location) { LastUsed = now };
        return slot;
    }

    // Doors opened in the view, drawn at their open position.
    public DoorAnimator? Doors { get; set; }

    // Objects not drawn (those a cutscene playing replaces with its own).
    public IReadOnlySet<MapEntity>? Hidden { get; set; }

    // Bumped when what casts a shadow changes: objects moved or the map cleared (_castersVersion), the streaming's
    // models loaded or released and the list of objects around (_streamedVersion). See CastersChanged.
    private int _castersVersion;
    private int _streamedVersion;
    private (int Casters, int Streamed, int Structure, int Doors, IReadOnlySet<MapEntity>? Hidden, int HiddenCount) _castersSeen =
        (-1, -1, -1, -1, null, 0);

    // What changed among the objects casting a shadow since the last call: Edited (moved, added, removed, hidden, door
    // opened: shown at once) or Streamed (models loaded or released while moving around: may wait a little).
    public (bool Edited, bool Streamed) CastersChanged()
    {
        var now = ChangeStamp();
        var seen = _castersSeen;
        _castersSeen = now;
        bool edited = now.Casters != seen.Casters || now.Structure != seen.Structure || now.Doors != seen.Doors
            || !ReferenceEquals(now.Hidden, seen.Hidden) || now.HiddenCount != seen.HiddenCount;
        return (edited, now.Streamed != seen.Streamed);
    }

    private (int Casters, int Streamed, int Structure, int Doors, IReadOnlySet<MapEntity>? Hidden, int HiddenCount) ChangeStamp()
    {
        for (int i = 0; i < _visible.Count; i++)
        {
            if (!_visible[i].IsCurrent)
            {
                _visible[i] = Refresh(_visible[i]);
                _castersVersion++;
            }
        }
        return (_castersVersion, _streamedVersion, _library?.StructureVersion ?? 0, Doors?.Version ?? 0, Hidden, Hidden?.Count ?? 0);
    }

    public void Draw(ModelRenderer renderer, Matrix4x4 viewProjection, IReadOnlyList<MapEntity> selected, Vector3 camera, float maxDistance,
        Action? beforeTranslucent = null, OcclusionCuller? occlusion = null)
    {
        var frustum = new Frustum(viewProjection);
        _lastFrustum = frustum;
        double now = _clock.Elapsed.TotalSeconds;
        long triangles = 0;
        int holes = 0;
        float holeSize = 0f;
        var fallbacksDrawn = _fallbacksDrawn;
        fallbacksDrawn.Clear();
        _drawn.Clear();
        _selectedSet.Clear();
        _selectedSet.UnionWith(selected);

        renderer.Begin(ModelPass.Solid);
        for (int i = 0; i < _visible.Count; i++)
        {
            if (!_visible[i].IsCurrent)
                _visible[i] = Refresh(_visible[i]);
            var entity = _visible[i];
            if (entity.Entity.IsDeleted)
                continue; // Deleted since the list was made (it is being made again).
            if (Hidden is { Count: > 0 } hidden && hidden.Contains(entity.Entity))
                continue;
            var slot = SlotOf(entity, now);
            slot.LastUsed = now;
            if (!slot.Loaded)
            {
                // Not loaded yet: show the lower-detail parent instead (once), to avoid holes.
                ModelSlot? fallbackSlot = null;
                if (entity.Fallback is { } fallback && !fallback.Entity.IsDeleted)
                {
                    fallbackSlot = SlotOf(fallback, now);
                    fallbackSlot.LastUsed = now;
                }
                if (fallbackSlot is not { Loaded: true })
                {
                    if (frustum.Intersects(entity.SphereCenter, entity.SphereRadius)
                        && Vector3.Distance(camera, entity.SphereCenter) - entity.SphereRadius <= maxDistance)
                    {
                        holes++;
                        holeSize += entity.SphereRadius / MathF.Max(1f, Vector3.Distance(camera, entity.SphereCenter));
                    }
                    continue;
                }
                if (!fallbacksDrawn.Add(entity.Fallback!.Entity))
                    continue;
                slot = fallbackSlot;
                entity = entity.Fallback;
            }

            var model = slot.Model;
            // An opened door leaves its closed sphere: twice the radius covers it.
            var transform = entity.Transform;
            float radius = entity.SphereRadius;
            if (Doors is { Count: > 0 } doors && doors.TryGetPose(entity.Entity, out var opened))
            {
                transform = opened * transform;
                radius *= 2f;
            }
            if (model is null || !frustum.Intersects(entity.SphereCenter, radius)
                || Vector3.Distance(camera, entity.SphereCenter) - radius > maxDistance)
                continue;
            // The selection stays visible, so it can still be seen and moved.
            bool isSelected = _selectedSet.Count > 0 && _selectedSet.Contains(entity.Entity);
            if (occlusion is not null && !isSelected && occlusion.IsHidden(entity.SphereCenter, radius))
                continue;

            var tint = isSelected ? SelectedTint : Vector3.One;
            renderer.Draw(model, transform, viewProjection, tint);
            _drawn.Add(new DrawnEntity(entity.Entity, model, transform, tint));
            triangles += model.TriangleCount;
        }

        beforeTranslucent?.Invoke();

        // Decals and glass over the solid meshes of every object, farthest first (they don't write depth: a far pane
        // drawn last would cover a near one).
        renderer.Begin(ModelPass.Translucent);
        var drawn = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_drawn);
        for (int i = drawn.Length - 1; i >= 0; i--)
            renderer.Draw(drawn[i].Model, drawn[i].Transform, viewProjection, drawn[i].Tint);

        DrawnObjectCount = _drawn.Count;
        DrawnTriangleCount = triangles;
        HoleCount = holes;
        HoleSize = holeSize;
    }

    // The objects already loaded within radius of center, but except (the model workshop draws them around its model).
    public List<(GpuModel Model, Matrix4x4 Transform)> LoadedAround(Vector3 center, float radius, MapEntity except)
    {
        var result = new List<(GpuModel, Matrix4x4)>();
        foreach (var entity in _visible)
        {
            if (entity.Entity == except || entity.Entity.IsDeleted || entity.Slot is not { Loaded: true, Model: { } model }
                || Vector3.Distance(entity.SphereCenter, center) - entity.SphereRadius > radius)
                continue;
            result.Add((model, entity.Transform));
        }
        return result;
    }

    // Draws the objects around the camera into the sun's shadow images, also those off screen (their shadow may fall
    // in view).
    // alsoCasting: draws what else casts a shadow into each image, seen through the light's matrix.
    public void DrawShadows(ModelRenderer renderer, ShadowMaps shadows, Action<Matrix4x4>? alsoCasting = null)
    {
        renderer.BeginShadow();
        double now = _clock.Elapsed.TotalSeconds;
        var fallbacksDrawn = _fallbacksDrawn;
        fallbacksDrawn.Clear();
        for (int cascade = 0; cascade < ShadowMaps.CascadeCount; cascade++)
        {
            if (!shadows.MustDraw(cascade))
                continue; // Still valid.
            shadows.BeginCascade(cascade);
            var lightViewProjection = shadows.Cascades[cascade];
            var frustum = new Frustum(lightViewProjection);
            float minRadius = shadows.TexelSizes[cascade] * 2f;
            fallbacksDrawn.Clear();
            for (int i = 0; i < _visible.Count; i++)
            {
                if (!_visible[i].IsCurrent)
                    _visible[i] = Refresh(_visible[i]);
                var entity = _visible[i];
                if (entity.Entity.IsDeleted || Hidden is { Count: > 0 } hidden && hidden.Contains(entity.Entity))
                    continue;
                var slot = SlotOf(entity, now);
                if (!slot.Loaded)
                {
                    // Not loaded yet: the parent shown instead casts the shadow.
                    if (entity.Fallback is not { } fallback || fallback.Entity.IsDeleted || !fallbacksDrawn.Add(fallback.Entity))
                        continue;
                    slot = SlotOf(fallback, now);
                    if (!slot.Loaded)
                        continue;
                    entity = fallback;
                }
                var model = slot.Model;
                if (model is null || entity.SphereRadius < minRadius || !frustum.Intersects(entity.SphereCenter, entity.SphereRadius))
                    continue;
                var transform = Doors is { Count: > 0 } doors && doors.TryGetPose(entity.Entity, out var opened)
                    ? opened * entity.Transform : entity.Transform;
                renderer.DrawShadow(model, transform, lightViewProjection);
            }
            alsoCasting?.Invoke(lightViewProjection);
        }
    }

    // The objects within radius of the camera, also those off screen (the water may mirror them), for the ray tracing.
    // Listed again only when the camera has moved a little, an object changed, or after a moment (models loaded):
    // otherwise the ray tracing keeps the last list.
    public void AddRayInstances(RayTracedReflections rays, Vector3 camera, float radius)
    {
        double now = _clock.Elapsed.TotalSeconds;
        var stamp = ChangeStamp();
        var last = _rayList;
        bool edited = stamp.Casters != last.Stamp.Casters || stamp.Structure != last.Stamp.Structure || stamp.Doors != last.Stamp.Doors
            || !ReferenceEquals(stamp.Hidden, last.Stamp.Hidden) || stamp.HiddenCount != last.Stamp.HiddenCount;
        // Models streamed in or out, or made ready for the ray tracing: listed again at most twice a second.
        bool streamed = stamp.Streamed != last.Stamp.Streamed || rays.ReadyModelCount != last.Ready;
        if (ReferenceEquals(rays, last.Rays) && Vector3.Distance(camera, last.Camera) < 10f && !edited && (!streamed || now - last.Time < 0.5))
            return;
        _rayList = (rays, camera, now, stamp, rays.ReadyModelCount);
        rays.BeginObjects();
        var fallbacksDrawn = _rayFallbacks;
        fallbacksDrawn.Clear();
        for (int i = 0; i < _visible.Count; i++)
        {
            if (!_visible[i].IsCurrent)
                _visible[i] = Refresh(_visible[i]);
            var entity = _visible[i];
            if (entity.Entity.IsDeleted || Hidden is { Count: > 0 } hidden && hidden.Contains(entity.Entity))
                continue;
            var slot = SlotOf(entity, now);
            if (!slot.Loaded)
            {
                if (entity.Fallback is not { } fallback || fallback.Entity.IsDeleted || !fallbacksDrawn.Add(fallback.Entity))
                    continue;
                slot = SlotOf(fallback, now);
                if (!slot.Loaded)
                    continue;
                entity = fallback;
            }
            if (slot.Model is not { } model || Vector3.Distance(camera, entity.SphereCenter) - entity.SphereRadius > radius)
                continue;
            var transform = Doors is { Count: > 0 } doors && doors.TryGetPose(entity.Entity, out var opened)
                ? opened * entity.Transform : entity.Transform;
            rays.Add(model, transform);
        }
    }

    public void DrawWater(WaterRenderer water)
    {
        foreach (var drawn in _drawn)
        {
            if (drawn.Model.HasWaterParts)
                water.DrawMesh(drawn.Model, drawn.Transform);
        }
    }

    private VisibleEntity Refresh(VisibleEntity visible)
    {
        if (_library is null || _catalog is null)
            return visible;
        var fallback = visible.Fallback is { IsCurrent: false } old ? Describe(_library, _catalog, old.Entity) : visible.Fallback;
        var placed = visible.Revision != visible.Entity.Revision ? Describe(_library, _catalog, visible.Entity) : visible;
        return (placed ?? visible) with { Fallback = fallback };
    }

    // The object seen at pixel (x, y) of the last frame drawn, null if none: the objects are drawn again into buffer,
    // each with its number (back buffer to rebind afterwards).
    public MapEntity? Pick(ModelRenderer renderer, PickBuffer buffer, Matrix4x4 viewProjection, int width, int height, int x, int y) =>
        PickHit(renderer, buffer, viewProjection, width, height, x, y, null)?.Entity;

    // The object at pixel (x, y), leaving out some objects (those already picked there), with the 3D point clicked and
    // whether the object is only an overlay (decal, painted shadow, glass).
    public (MapEntity Entity, Vector3 Point, bool Overlay)? PickHit(ModelRenderer renderer, PickBuffer buffer, Matrix4x4 viewProjection,
        int width, int height, int x, int y, IReadOnlySet<MapEntity>? exclude)
    {
        buffer.Begin(width, height);
        renderer.BeginPick();
        for (int i = 0; i < _drawn.Count; i++)
        {
            if (exclude is null || !exclude.Contains(_drawn[i].Entity))
                renderer.DrawPick(_drawn[i].Model, _drawn[i].Transform, viewProjection, (uint)(i + 1));
        }

        uint number = buffer.Read(x, y);
        if (number < 1 || number > _drawn.Count)
            return null;
        var drawn = _drawn[(int)number - 1];
        float depth = buffer.ReadDepth(x, y);
        var point = Vector3.Zero;
        if (depth > 0f && Matrix4x4.Invert(viewProjection, out var inverse))
        {
            var clip = new Vector4((x + 0.5f) / width * 2f - 1f, 1f - (y + 0.5f) / height * 2f, depth, 1f);
            var world = Vector4.Transform(clip, inverse);
            if (Math.Abs(world.W) > 1e-12f)
                point = new Vector3(world.X, world.Y, world.Z) / world.W;
        }
        return (drawn.Entity, point, drawn.Model.IsOverlay);
    }

    // The objects seen in the rectangle [x0, x1) x [y0, y1) whose position is inside it too (the ground or a large
    // building that only passes through the rectangle is left out).
    public List<MapEntity> PickRegion(ModelRenderer renderer, PickBuffer buffer, Matrix4x4 viewProjection, int width, int height,
        int x0, int y0, int x1, int y1)
    {
        buffer.Begin(width, height);
        renderer.BeginPick();
        for (int i = 0; i < _drawn.Count; i++)
            renderer.DrawPick(_drawn[i].Model, _drawn[i].Transform, viewProjection, (uint)(i + 1));
        var picked = new List<MapEntity>();
        var seen = new HashSet<MapEntity>();
        foreach (uint number in buffer.ReadRegion(x0, y0, x1, y1))
        {
            if (number < 1 || number > _drawn.Count)
                continue;
            var entity = _drawn[(int)number - 1].Entity;
            var clip = Vector4.Transform(new Vector4(entity.Position, 1f), viewProjection);
            if (clip.W <= 0f)
                continue;
            float sx = (clip.X / clip.W * 0.5f + 0.5f) * width, sy = (0.5f - clip.Y / clip.W * 0.5f) * height;
            if (sx >= x0 && sy >= y0 && sx < x1 && sy < y1 && seen.Add(entity))
                picked.Add(entity);
        }
        return picked;
    }

    // The surface seen at pixel (x, y), for placing an object: the models are drawn again only around the pixel, into a
    // small buffer of their own (cheap enough for every frame), giving the object, the 3D point and the surface's
    // normal (turned towards viewer).
    public (MapEntity Entity, Vector3 Point, Vector3 Normal)? PickSurface(ModelRenderer renderer, PickBuffer buffer, Matrix4x4 viewProjection,
        int width, int height, int x, int y, Vector3 viewer)
    {
        const int Size = 16, Half = Size / 2, Step = 3;
        float sx = width / (float)Size, sy = height / (float)Size;
        var window = Matrix4x4.Identity;
        window.M11 = sx;
        window.M22 = sy;
        window.M41 = -(x / (float)width * 2f - 1f) * sx;
        window.M42 = -(1f - y / (float)height * 2f) * sy;
        var narrow = viewProjection * window;

        buffer.Begin(Size, Size);
        renderer.BeginPick();
        for (int i = 0; i < _drawn.Count; i++)
            renderer.DrawPick(_drawn[i].Model, _drawn[i].Transform, narrow, (uint)(i + 1));
        uint number = buffer.Read(Half, Half);
        if (number < 1 || number > _drawn.Count || !Matrix4x4.Invert(viewProjection, out var inverse))
            return null;

        Vector3? At(int i, int j)
        {
            if (buffer.Read(i, j) != number)
                return null; // Another object: its surface says nothing of this one.
            float depth = buffer.ReadDepth(i, j);
            if (depth <= 0f)
                return null;
            var clip = new Vector4((x - Half + i + 0.5f) / width * 2f - 1f, 1f - (y - Half + j + 0.5f) / height * 2f, depth, 1f);
            var world = Vector4.Transform(clip, inverse);
            return Math.Abs(world.W) < 1e-12f ? null : new Vector3(world.X, world.Y, world.Z) / world.W;
        }

        if (At(Half, Half) is not { } center)
            return null;
        var across = (At(Half + Step, Half) ?? center) - (At(Half - Step, Half) ?? center);
        var down = (At(Half, Half + Step) ?? center) - (At(Half, Half - Step) ?? center);
        var normal = Vector3.Cross(across, down);
        normal = normal.LengthSquared() < 1e-12f ? Vector3.UnitZ : Vector3.Normalize(normal);
        if (Vector3.Dot(normal, viewer - center) < 0f)
            normal = -normal;
        return (_drawn[(int)number - 1].Entity, center, normal);
    }

    // The objects drawn at the last frame whose position is within distance of point.
    public IEnumerable<MapEntity> DrawnNear(Vector3 point, float distance)
    {
        float squared = distance * distance;
        foreach (var drawn in _drawn)
        {
            if (Vector3.DistanceSquared(drawn.Transform.Translation, point) <= squared)
                yield return drawn.Entity;
        }
    }

    // The 3D point of the drawn models at pixel (x, y) of the view, null if none is there (sky).
    public Vector3? PickPoint(ModelRenderer renderer, PickBuffer buffer, Matrix4x4 viewProjection, int width, int height, int x, int y)
    {
        if (Pick(renderer, buffer, viewProjection, width, height, x, y) is null)
            return null;
        float depth = buffer.ReadDepth(x, y);
        if (depth <= 0f || !Matrix4x4.Invert(viewProjection, out var inverse))
            return null;
        var clip = new Vector4((x + 0.5f) / width * 2f - 1f, 1f - (y + 0.5f) / height * 2f, depth, 1f);
        var world = Vector4.Transform(clip, inverse);
        return Math.Abs(world.W) < 1e-12f ? null : new Vector3(world.X, world.Y, world.Z) / world.W;
    }

    // Nearest first (drawn in this order, the GPU skips what is hidden), with the order to ask for their models.
    private static (List<VisibleEntity> Visible, int[] RequestOrder) FindVisible(MapLibrary library, ModelCatalog catalog, Vector3 camera,
        float multiplier, int hour)
    {
        var parents = new Dictionary<MapEntity, VisibleEntity?>();
        var result = new List<(VisibleEntity Entity, float Distance)>();
        foreach (var entity in LodSelector.Select(library, camera, multiplier, hour))
        {
            if (Describe(library, catalog, entity) is not { } visible)
                continue;
            if (entity.Parent is { } parent)
            {
                if (!parents.TryGetValue(parent, out var fallback))
                    parents[parent] = fallback = Describe(library, catalog, parent);
                visible = visible with { Fallback = fallback };
            }
            result.Add((visible, Vector3.Distance(camera, visible.SphereCenter)));
        }
        var sorted = result.OrderBy(r => r.Distance).ToList();
        // Biggest on screen first: a district model far away fills more of the view than a small prop near by, and
        // a fast flight then leaves far fewer holes.
        var order = Enumerable.Range(0, sorted.Count)
            .OrderBy(i => sorted[i].Distance / MathF.Max(sorted[i].Entity.SphereRadius, 0.5f)).ToArray();
        return (sorted.Select(r => r.Entity).ToList(), order);
    }

    private static VisibleEntity? Describe(MapLibrary library, ModelCatalog catalog, MapEntity entity)
    {
        var archetype = library.GetArchetype(entity.ArchetypeHash);
        if (archetype is null || catalog.Locate(archetype) is not { } location)
            return null;

        // Revision read first: if the editor moves the object meanwhile (this may run on a background thread),
        // the transform is computed again at the next frame drawn.
        int revision = entity.Revision;
        var transform = entity.Transform;
        var sphereCenter = Vector3.Transform(archetype.SphereCenter, transform);
        float sphereRadius = archetype.SphereRadius * MathF.Max(entity.Scale.X, entity.Scale.Z);
        return new VisibleEntity(entity, revision, transform, location, sphereCenter, sphereRadius);
    }

    // Biggest on screen first, those in view before those behind the camera.
    private void RequestModels()
    {
        if (_lastFrustum is { } frustum)
        {
            foreach (int i in _requestOrder)
            {
                var entity = _visible[i];
                if (_pendingCount >= MaxPendingReads)
                    return;
                if (entity.Slot is { Released: false, Loaded: true })
                    continue;
                if (frustum.Intersects(entity.SphereCenter, entity.SphereRadius))
                    Request(entity);
            }
        }
        foreach (int i in _requestOrder)
        {
            if (_pendingCount >= MaxPendingReads)
                return;
            Request(_visible[i]);
        }
    }

    private void Request(VisibleEntity entity) =>
        Request(SlotOf(entity, _clock.Elapsed.TotalSeconds), _library?.GetArchetype(entity.Entity.ArchetypeHash));

    // The model of an archetype, for what draws it by itself (grass): read like those of the objects and kept as
    // long as it is asked for; null until it is loaded (or if it has none).
    public GpuModel? SharedModel(uint archetypeHash)
    {
        if (_library?.GetArchetype(archetypeHash) is not { } archetype || _catalog?.Locate(archetype) is not { } location)
            return null;
        double now = _clock.Elapsed.TotalSeconds;
        var slot = SlotAt(location, now);
        slot.LastUsed = now;
        if (slot.Loaded)
            return slot.Model;
        if (_pendingCount < MaxPendingReads)
            Request(slot, archetype);
        return null;
    }

    private void Request(ModelSlot slot, Archetype? archetype)
    {
        if (slot.Loaded || slot.Pending || _requests.Reader.Count >= MaxQueuedRequests)
            return;
        int ticket = Volatile.Read(ref slot.Ticket) + 1;
        Volatile.Write(ref slot.Ticket, ticket);
        if (!_requests.Writer.TryWrite((slot, ticket, _generation, archetype?.BoundsMin ?? Vector3.Zero, archetype?.BoundsMax ?? Vector3.Zero)))
            return; // Closing.
        slot.Pending = true;
        _pendingCount++;
    }

    // After the camera moved: the models still on their way but no longer near are not read (those near go first).
    private void DropUnwantedRequests()
    {
        if (_pendingCount == 0)
            return;
        var wanted = new HashSet<ModelLocation>();
        foreach (var entity in _visible)
        {
            wanted.Add(entity.Location);
            for (var fallback = entity.Fallback; fallback is not null; fallback = fallback.Fallback)
                wanted.Add(fallback.Location);
        }
        foreach (var slot in _slots.Values)
        {
            if (!slot.Pending || wanted.Contains(slot.Location))
                continue;
            Volatile.Write(ref slot.Ticket, slot.Ticket + 1);
            slot.Pending = false;
            _pendingCount--;
        }
    }

    // A result made for a map or a request no longer current: its GPU resources are released at once.
    private bool Outdated(ModelSlot slot, int ticket, int generation) =>
        generation != _generation || Volatile.Read(ref slot.Ticket) != ticket || _stop.IsCancellationRequested;

    // Only puts in place what the reading threads already sent to the GPU: cheap, the frame doesn't stutter.
    private void UploadArrivedModels(ModelRenderer renderer)
    {
        for (int n = 0; n < MaxUploadsPerFrame && _results.TryDequeue(out var result); n++)
        {
            if (result.Generation != _generation)
            {
                result.Dispose();
                continue;
            }
            var slot = SlotAt(result.Location, _clock.Elapsed.TotalSeconds);
            if (slot.Pending)
            {
                slot.Pending = false;
                _pendingCount--;
            }
            if (slot.Loaded)
            {
                result.Dispose();
                continue; // Already there: one copy is kept.
            }
            if (result.Textures.Any(mesh => mesh.Any(k => k is { } key && !result.Created.ContainsKey(key) && !_textures.ContainsKey(key))))
            {
                result.Dispose();
                continue; // A texture found on the GPU was released meanwhile: the model is asked for again.
            }
            foreach (var error in result.Errors)
            {
                // The same model may be read again after being released: its errors are listed once.
                if (_errorSet.Add(error))
                    Errors.Add(error);
            }

            // Another thread may have sent the same texture meanwhile: one copy is kept.
            foreach (var (key, created) in result.Created)
            {
                if (_textures.ContainsKey(key))
                {
                    created?.Dispose();
                    continue;
                }
                _textures[key] = new SharedTexture(created);
                _texturesOnGpu[key] = 0;
                _gpuBytes += created?.ByteSize ?? 0;
            }

            // A null entry means "no model": remembered so it is not requested again.
            GpuModel? model = null;
            slot.Textures = [];
            if (result.Model is not null)
            {
                var textures = new GpuTexture?[result.Textures.Length][];
                var keys = new List<TextureKey>();
                for (int i = 0; i < textures.Length; i++)
                {
                    textures[i] = new GpuTexture?[result.Textures[i].Length];
                    for (int t = 0; t < textures[i].Length; t++)
                    {
                        if (result.Textures[i][t] is not { } key)
                            continue;
                        var shared = _textures[key];
                        textures[i][t] = shared.Texture;
                        if (!keys.Contains(key))
                        {
                            shared.Users++;
                            keys.Add(key);
                        }
                    }
                }
                slot.Textures = keys.ToArray();
                model = renderer.Finish(result.Model, textures);
                _gpuBytes += model.ByteSize;
                _loadedCount++;
            }
            slot.Model = model;
            slot.Loaded = true;
            slot.LastUsed = _clock.Elapsed.TotalSeconds;
            _streamedVersion++;
        }
    }

    private void EvictUnusedModels(bool enabled)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _lastEviction < 1.0)
            return;
        _lastEviction = now;

        // Slots being read stay: their model is on its way.
        _toRelease.Clear();
        foreach (var slot in _slots.Values)
        {
            if (!slot.Pending && (!enabled || now - slot.LastUsed > UnusedModelLifetime))
                _toRelease.Add(slot);
        }
        bool released = false;
        foreach (var slot in _toRelease)
            released |= Release(slot);
        if (MemoryBudget is not null)
            MemoryLimit = MemoryBudget();
        if (enabled && MemoryLimit is var budget && _gpuBytes > budget)
        {
            // Oldest first, never those of the list to draw (they would be read again at once).
            foreach (var slot in _slots.Values.Where(s => s.Loaded && now - s.LastUsed > UnusedModelLifetimeLowMemory)
                         .OrderBy(s => s.LastUsed).ToList())
            {
                if (_gpuBytes <= budget)
                    break;
                released |= Release(slot);
            }
        }
        if (released)
            _drawn.Clear(); // May refer to released models: rebuilt at the next frame drawn.
    }

    // True if a model was on the GPU for it.
    private bool Release(ModelSlot slot)
    {
        _slots.Remove(slot.Location);
        slot.Released = true;
        if (!slot.Loaded)
            return false;
        slot.Loaded = false;
        _streamedVersion++;
        if (slot.Model is { } model)
        {
            _gpuBytes -= model.ByteSize;
            model.Dispose();
            _loadedCount--;
        }
        slot.Model = null;
        var keys = slot.Textures;
        slot.Textures = [];
        foreach (var key in keys)
        {
            if (_textures.TryGetValue(key, out var shared) && --shared.Users <= 0)
            {
                _texturesOnGpu.TryRemove(key, out _);
                _gpuBytes -= shared.Texture?.ByteSize ?? 0;
                shared.Texture?.Dispose();
                _textures.Remove(key);
            }
        }
        return true;
    }

    private async Task ReadModelsInBackground()
    {
        try
        {
            await foreach (var (slot, ticket, generation, boundsMin, boundsMax) in _requests.Reader.ReadAllAsync(_stop.Token))
            {
                var location = slot.Location;
                var (reader, resolver, renderer) = (_reader, _resolver, _renderer);
                if (Outdated(slot, ticket, generation) || reader is null || renderer is null)
                    continue;
                var errors = new List<string>();
                PreparedModel? prepared = null;
                var created = new Dictionary<TextureKey, GpuTexture?>();
                try
                {
                    // .ydd files hold many models: the last few files read are kept.
                    ModelData? model;
                    try
                    {
                        var models = _recentFiles.Get(location.Path, reader.ReadModels);
                        model = models.GetValueOrDefault(location.ModelHash);
                    }
                    catch (InvalidDataException ex) when (ProtectedFile.IsError(ex))
                    {
                        // Locked by FiveM's Asset Escrow: never decrypted, its archetype's box stands in for it.
                        model = ProtectedBox(location.ModelHash, boundsMin, boundsMax);
                    }
                    if (Outdated(slot, ticket, generation))
                        continue; // Nothing on the GPU yet.
                    TextureKey?[][] keys = [];
                    if (model is not null && (prepared = renderer.Prepare(model, _rayGeometry)) is not null && resolver is not null)
                    {
                        var resolved = resolver.Resolve(location, model, errors, isOnGpu: _texturesOnGpu.ContainsKey, surfaces: _surfaces);
                        keys = new TextureKey?[resolved.Length][];
                        for (int i = 0; i < resolved.Length; i++)
                        {
                            keys[i] = new TextureKey?[resolved[i].Length];
                            for (int t = 0; t < resolved[i].Length; t++)
                            {
                                if (resolved[i][t] is not { } texture)
                                    continue;
                                keys[i][t] = texture.Key;
                                if (texture.Data is not null && !created.ContainsKey(texture.Key))
                                    created[texture.Key] = renderer.UploadTexture(texture.Data);
                            }
                        }
                    }
                    var loaded = new LoadedModel(location, generation, prepared, keys, created, errors);
                    Prepared?.Invoke(location);
                    if (Outdated(slot, ticket, generation))
                    {
                        loaded.Dispose();
                        Interlocked.Increment(ref _droppedResults);
                        continue;
                    }
                    _results.Enqueue(loaded);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    prepared?.Dispose();
                    foreach (var texture in created.Values)
                        texture?.Dispose();
                    // Any error, not only the expected ones: an exception escaping this loop would stop it for good,
                    // and no detailed model would load anymore (the map would stay on its LOD models).
                    errors.Add($"{Path.GetFileName(location.Path)} : {ex.Message}");
                    if (ex is not (InvalidDataException or IOException))
                        Diagnostics.ErrorLog.Add(L($"Modèle {Path.GetFileName(location.Path)}"), ex);
                    if (!Outdated(slot, ticket, generation))
                        _results.Enqueue(new LoadedModel(location, generation, null, [], [], errors));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Application closing.
        }
    }

    private void Clear()
    {
        _generation++;
        _castersVersion++;
        _recentFiles = new(RecentFileCacheSize);
        _drawn.Clear();
        foreach (var slot in _slots.Values)
        {
            slot.Released = true;
            slot.Model?.Dispose();
            slot.Model = null;
            slot.Loaded = false;
        }
        foreach (var shared in _textures.Values)
            shared.Texture?.Dispose();
        _slots.Clear();
        _pendingCount = 0;
        _loadedCount = 0;
        _textures.Clear();
        _texturesOnGpu.Clear();
        _gpuBytes = 0;
        while (_results.TryDequeue(out var result))
            result.Dispose();
        _visible = new List<VisibleEntity>();
        _requestOrder = [];
        _building = null; // Still running on the previous map: its result is dropped.
        _builtCenter = new Vector2(float.NaN);
        Errors.Clear();
        _errorSet.Clear();
    }

    // Stops the reading threads and waits for the model each one has in hand (a few seconds at most, the window is
    // closing), then releases everything they made: before the renderer and the archives go.
    public void Dispose()
    {
        _stop.Cancel();
        _requests.Writer.TryComplete();
        try
        {
            Task.WaitAll(_readers, StopWait);
        }
        catch (AggregateException)
        {
        }
        Clear();
    }
}
