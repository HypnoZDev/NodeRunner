using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Channels;
using NodeRunner.Data.Collisions;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// Streams the map collision (.ybn, in the chosen version: peds, vehicles or other) around the camera: files within the
// chosen radius are read and turned into triangles on a background thread (nearest first), sent to the GPU a few per
// frame, and released when the camera moves away. The collision of the interiors (MLO) placed there is shown too (in the
// peds version, the only one kept for interiors). Hand changes (CollisionEdits) are shown, and the triangles are kept
// for selecting polygons.
internal sealed class CollisionLayer : IDisposable
{
    public const float MinRadius = 50f;
    public const float MaxRadius = 600f;
    public const string LayerPrefix = "Collision.";

    private const int MaxPendingReads = 4;
    private const int MaxMeshUploadsPerFrame = 2;
    private const float UnloadMargin = 150f;
    private const int InteriorRefreshFrames = 30;

    // Lifted along the triangle normal so the surfaces do not flicker against the models they follow.
    private const float SurfaceOffset = 0.03f;
    private const float SurfaceAlpha = 0.5f;
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(0.4f, 0.3f, 0.85f));

    public static readonly IReadOnlyList<CollisionSurface> Surfaces = Enum.GetValues<CollisionSurface>();

    private readonly Dictionary<CollisionFile, FileMeshes> _loaded = new();
    private readonly HashSet<CollisionFile> _pending = new();
    private readonly Channel<(CollisionFile File, int Generation, CollisionFileEdit? Edit)> _requests =
        Channel.CreateUnbounded<(CollisionFile, int, CollisionFileEdit?)>();
    private readonly ConcurrentQueue<(CollisionFile File, int Generation, CollisionMesh? Mesh, CollisionMesh? Shown, bool Edited, IReadOnlyList<CollisionMove> Moves, TriangleBatch[]? Batches, string? Error)> _results = new();
    private readonly CancellationTokenSource _stop = new();

    private CollisionCatalog? _catalog;
    private volatile int _generation;
    private CollisionKind _kind;
    private CollisionEdits? _edits;
    private int _editsRevision = -1;
    private List<CollisionFile> _interiors = [];

    // Files made by NodeRunner (CollisionFileEdit.Created), with a box around their shapes: shown from their edits
    // only, saved or not.
    private List<CollisionFile> _created = [];
    private const float CreatedMargin = 50f;
    private int _interiorFrames;

    public CollisionLayer()
    {
        Task.Run(ReadFilesInBackground);
    }

    public static string Label(CollisionSurface surface) => surface switch
    {
        CollisionSurface.Road => L("Routes, trottoirs, béton"),
        CollisionSurface.Terrain => L("Terrain (terre, sable, roche)"),
        CollisionSurface.Vegetation => L("Végétation (herbe, buissons)"),
        CollisionSurface.Water => L("Eau"),
        CollisionSurface.Glass => L("Verre"),
        CollisionSurface.Building => L("Bâtiments et objets"),
        _ => surface.ToString(),
    };

    public static string KindLabel(CollisionKind kind) => kind switch
    {
        CollisionKind.Vehicle => L("Véhicules (hi@)"),
        CollisionKind.Other => L("Autre (ma@)"),
        _ => L("Piétons et objets"),
    };

    public static Vector4 Color(CollisionSurface surface) => surface switch
    {
        CollisionSurface.Road => new(0.62f, 0.64f, 0.7f, 1f),
        CollisionSurface.Terrain => new(0.85f, 0.62f, 0.35f, 1f),
        CollisionSurface.Vegetation => new(0.35f, 0.8f, 0.3f, 1f),
        CollisionSurface.Water => new(0.2f, 0.55f, 1f, 1f),
        CollisionSurface.Glass => new(0.55f, 0.9f, 0.95f, 1f),
        CollisionSurface.Building => new(0.95f, 0.45f, 0.75f, 1f),
        _ => Vector4.One,
    };

    public static string LayerName(CollisionSurface surface) => LayerPrefix + surface;

    public int LoadedFileCount => _loaded.Count;
    public int PendingFileCount => _pending.Count;
    public int TriangleCount => _loaded.Values.Sum(f => f.TriangleCount);

    public List<string> Errors { get; } = new();

    public CollisionKind Kind => _kind;

    public void Update(WorldLoader loader, ColorRenderer renderer, Vector3 cameraPosition, float radius, bool enabled,
        CollisionKind kind, CollisionEdits edits)
    {
        if (loader.Collisions != _catalog || kind != _kind)
        {
            Clear();
            _catalog = loader.Collisions;
            _kind = kind;
        }
        if (_catalog is null)
            return;
        _edits = edits;
        if (edits.Revision != _editsRevision)
        {
            _editsRevision = edits.Revision;
            FindCreated(edits);
            ApplyEdits(renderer, edits);
        }

        var position = new Vector2(cameraPosition.X, cameraPosition.Y);
        if (enabled)
        {
            if (_interiorFrames-- <= 0)
            {
                _interiorFrames = InteriorRefreshFrames;
                FindInteriors(loader, position, radius);
            }
            RequestFiles(position, radius);
        }

        UploadArrivedFiles(renderer);
        ReleaseFarFiles(position, enabled ? radius + UnloadMargin : -1f);
    }

    public void Draw(ColorRenderer renderer, Matrix4x4 viewProjection, Vector3 cameraPosition, Func<CollisionSurface, bool> isVisible)
    {
        foreach (var file in _loaded.Values)
        {
            for (int i = 0; i < file.Surfaces.Length; i++)
            {
                if (file.Surfaces[i] is { } mesh && isVisible((CollisionSurface)i))
                    renderer.Draw(mesh, viewProjection, cameraPosition);
            }
        }
    }

    // The interiors placed around, each with its collision file; one moved or deleted is dropped.
    private void FindInteriors(WorldLoader loader, Vector2 position, float radius)
    {
        var found = new List<CollisionFile>();
        if (_kind == CollisionKind.Standard && loader.Maps is { } library)
        {
            foreach (var interior in library.EntitiesAround(position, radius))
            {
                if (!interior.IsInterior || _catalog!.FindInteriorFile(interior.ArchetypeHash) is not { } path
                    || GroundSnap.WorldBox(interior, library.GetArchetype(interior.ArchetypeHash)) is not var (min, max))
                    continue;
                found.Add(new CollisionFile(path, Path.GetFileNameWithoutExtension(path), min, max, CollisionKind.Standard)
                {
                    Transform = interior.Transform,
                    IsInterior = true,
                });
            }
        }
        var kept = found.ToHashSet();
        foreach (var file in _loaded.Keys.Where(f => f.IsInterior && !kept.Contains(f)).ToList())
        {
            _loaded[file].Dispose();
            _loaded.Remove(file);
            _selectionShown = null;
            _shownVersion++;
        }
        _pending.RemoveWhere(f => f.IsInterior && !kept.Contains(f));
        _interiors = found;
    }

    // Box of each created file: kept while its shapes stay inside it, so that adding one does not read it again.
    private void FindCreated(CollisionEdits edits)
    {
        var found = new List<CollisionFile>();
        if (_kind == CollisionKind.Standard)
        {
            foreach (string path in edits.CreatedFiles)
            {
                var builder = new CollisionMeshBuilder();
                foreach (var shape in edits.For(path)?.AddedNow() ?? [])
                    shape.AddTo(builder);
                if (builder.Build() is not { } mesh)
                    continue;
                var old = _created.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (old is not null && Vector3.Min(old.BoundsMin, mesh.BoundsMin) == old.BoundsMin && Vector3.Max(old.BoundsMax, mesh.BoundsMax) == old.BoundsMax)
                    found.Add(old);
                else
                    found.Add(new CollisionFile(path, Path.GetFileNameWithoutExtension(path), mesh.BoundsMin - new Vector3(CreatedMargin),
                        mesh.BoundsMax + new Vector3(CreatedMargin), CollisionKind.Standard));
            }
        }
        var kept = found.ToHashSet();
        foreach (var file in _loaded.Keys.Where(f => IsCreatedPath(f.Path) || _created.Contains(f)).Where(f => !kept.Contains(f)).ToList())
        {
            _loaded[file].Dispose();
            _loaded.Remove(file);
            _selectionShown = null;
            _shownVersion++;
        }
        _pending.RemoveWhere(f => (IsCreatedPath(f.Path) || _created.Contains(f)) && !kept.Contains(f));
        _created = found;
    }

    private bool IsCreatedPath(string path) => _edits?.IsCreated(path) == true;

    private void RequestFiles(Vector2 position, float radius)
    {
        var interiors = _interiors.Where(f => DistanceTo(f, position) <= radius).OrderBy(f => DistanceTo(f, position));
        var created = _created.Where(f => DistanceTo(f, position) <= radius);
        // A created file already written in the project is in the catalog too, with an older box: its own box is used.
        foreach (var file in _catalog!.FilesAround(position, radius, _kind).Where(f => !IsCreatedPath(f.Path)).Concat(interiors).Concat(created))
        {
            if (_pending.Count >= MaxPendingReads)
                break;
            if (_loaded.ContainsKey(file) || !_pending.Add(file))
                continue;
            _requests.Writer.TryWrite((file, _generation, Snapshot(file.Path)));
        }
    }

    private void UploadArrivedFiles(ColorRenderer renderer)
    {
        for (int uploaded = 0; uploaded < MaxMeshUploadsPerFrame && _results.TryDequeue(out var result);)
        {
            if (result.Generation != _generation)
                continue; // Result of a previous map.

            if (!_pending.Remove(result.File))
                continue; // An interior moved or deleted meanwhile.
            if (_loaded.Remove(result.File, out var previous))
                previous.Dispose(); // read again with other moves
            if (result.Error is not null)
            {
                Errors.Add($"{result.File.Name}.ybn : {result.Error}");
                _loaded[result.File] = FileMeshes.Empty; // Don't retry a damaged file every frame.
                continue;
            }

            var batches = result.Batches ?? [];
            _loaded[result.File] = new FileMeshes(batches.Select(renderer.CreateMesh).ToArray(), batches.Sum(b => b.TriangleCount))
            {
                Mesh = result.Mesh,
                Shown = result.Shown,
                WasEdited = result.Edited,
                Moves = result.Moves,
            };
            // Changed while it was being read: shown again with the current changes.
            if (result.Mesh is not null && !SameMoves(result.Moves, MovesOf(result.File.Path)))
                ReadAgain(result.File);
            else if (result.Mesh is not null && (_edits?.For(result.File.Path) is not null || result.Edited))
                Rebuild(renderer, result.File);
            _selectionShown = null;
            _shownVersion++;
            uploaded++;
        }
    }

    private void ReleaseFarFiles(Vector2 position, float keepRadius)
    {
        var far = _loaded.Keys.Where(f => keepRadius < 0f || DistanceTo(f, position) > keepRadius).ToList();
        foreach (var file in far)
        {
            _loaded[file].Dispose();
            _loaded.Remove(file);
            _shownVersion++;
        }
    }

    private static float DistanceTo(CollisionFile file, Vector2 position)
    {
        var closest = Vector2.Clamp(position, new Vector2(file.BoundsMin.X, file.BoundsMin.Y), new Vector2(file.BoundsMax.X, file.BoundsMax.Y));
        return Vector2.Distance(closest, position);
    }

    private static TriangleBatch[] BuildBatches(CollisionMesh mesh, CollisionMaterials materials)
    {
        var batches = Surfaces.Select(_ => new TriangleBatch()).ToArray();
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            var a = mesh.Vertices[mesh.Indices[t * 3]];
            var b = mesh.Vertices[mesh.Indices[t * 3 + 1]];
            var c = mesh.Vertices[mesh.Indices[t * 3 + 2]];
            var cross = Vector3.Cross(b - a, c - a);
            if (cross.LengthSquared() < 1e-12f)
                continue; // degenerate
            var normal = Vector3.Normalize(cross);

            var surface = materials.Surface(mesh.Materials[t]);
            var baseColor = Color(surface);
            // Simple lighting so slopes, steps and walls are readable.
            float shade = 0.45f + 0.55f * MathF.Abs(Vector3.Dot(normal, LightDirection));
            var color = new Vector4(baseColor.X * shade, baseColor.Y * shade, baseColor.Z * shade, SurfaceAlpha);

            var lift = normal * SurfaceOffset;
            batches[(int)surface].AddTriangle(a + lift, b + lift, c + lift, color);
        }
        return batches;
    }

    private async Task ReadFilesInBackground()
    {
        try
        {
            await foreach (var (file, generation, edit) in _requests.Reader.ReadAllAsync(_stop.Token))
            {
                var catalog = _catalog;
                if (generation != _generation || catalog is null)
                    continue;
                try
                {
                    // Moved polygons: read from the moved file (exactly what will be written). Changes are in the file's
                    // space: applied before an interior's file is placed.
                    IReadOnlyList<CollisionMove> moves = edit?.Moves ?? [];
                    var mesh = edit?.Created == true ? EmptyMesh
                        : moves.Count > 0 ? catalog.ReadMoved(file.Path, moves) : catalog.Read(file);
                    var shown = mesh is null ? null : Placed(file, edit?.Apply(mesh, withMoves: false) ?? mesh);
                    _results.Enqueue((file, generation, mesh, shown, edit is not null, moves, shown is null ? null : BuildBatches(shown, catalog.Materials), null));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) // Any error would stop the loop for good.
                {
                    if (ex is not (InvalidDataException or IOException))
                        Diagnostics.ErrorLog.Add(L("Collisions"), ex);
                    _results.Enqueue((file, generation, null, null, false, [], null, ex.Message));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Application closing.
        }
    }

    // A created file's own content: nothing but its added shapes.
    private static readonly CollisionMesh EmptyMesh = new() { BoundsMin = Vector3.Zero, BoundsMax = Vector3.Zero, Vertices = [], Indices = [], Materials = [] };

    private static CollisionMesh Placed(CollisionFile file, CollisionMesh mesh) => file.IsInterior ? Placed(mesh, file.Transform) : mesh;

    // The triangles in world space (polygon numbers and materials unchanged).
    private static CollisionMesh Placed(CollisionMesh mesh, Matrix4x4 transform)
    {
        var vertices = new Vector3[mesh.Vertices.Count];
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i] = Vector3.Transform(mesh.Vertices[i], transform);
            min = Vector3.Min(min, vertices[i]);
            max = Vector3.Max(max, vertices[i]);
        }
        return new CollisionMesh
        {
            BoundsMin = vertices.Length > 0 ? min : mesh.BoundsMin,
            BoundsMax = vertices.Length > 0 ? max : mesh.BoundsMax,
            Vertices = vertices,
            Indices = mesh.Indices,
            Materials = mesh.Materials,
            Polygons = mesh.Polygons,
            Flags = mesh.Flags,
        };
    }

    // A copy, read by the background thread while the interface may change the original.
    private CollisionFileEdit? Snapshot(string path) => _edits?.For(path)?.Copy();

    private void ApplyEdits(ColorRenderer renderer, CollisionEdits edits)
    {
        foreach (var (file, meshes) in _loaded.ToList())
        {
            if (meshes.Mesh is null)
                continue;
            if (!SameMoves(meshes.Moves, MovesOf(file.Path)))
                ReadAgain(file); // shown as before until it is read again
            else if (meshes.WasEdited || edits.For(file.Path) is not null)
                Rebuild(renderer, file);
        }
    }

    private IReadOnlyList<CollisionMove> MovesOf(string path) => _edits?.For(path)?.Moves ?? (IReadOnlyList<CollisionMove>)[];

    private static bool SameMoves(IReadOnlyList<CollisionMove> a, IReadOnlyList<CollisionMove> b) =>
        a.Count == b.Count && a.Zip(b).All(p => ReferenceEquals(p.First, p.Second));

    private void ReadAgain(CollisionFile file)
    {
        if (_pending.Add(file))
            _requests.Writer.TryWrite((file, _generation, Snapshot(file.Path)));
    }

    private void Rebuild(ColorRenderer renderer, CollisionFile file)
    {
        var meshes = _loaded[file];
        if (meshes.Mesh is null || _catalog is null)
            return;
        var edit = _edits?.For(file.Path);
        meshes.Shown = Placed(file, edit?.Apply(meshes.Mesh, withMoves: false) ?? meshes.Mesh);
        meshes.WasEdited = edit is not null;
        var batches = BuildBatches(meshes.Shown, _catalog.Materials);
        foreach (var mesh in meshes.Surfaces) mesh?.Dispose();
        meshes.Surfaces = batches.Select(renderer.CreateMesh).ToArray();
        meshes.TriangleCount = batches.Sum(b => b.TriangleCount);
        _selectionShown = null; // its triangles may have changed
        _shownVersion++;
    }

    // Loaded collision as shown, for selecting polygons.
    public IEnumerable<(string Path, CollisionMesh Mesh)> ShownMeshes() =>
        _loaded.Where(f => f.Value.Shown is not null).Select(f => (f.Key.Path, f.Value.Shown!));

    public HashSet<CollisionPolygon> Pick(Matrix4x4 viewProjection, Vector2 viewport, Vector2 rectMin, Vector2 rectMax) =>
        CollisionPicker.Pick(ShownMeshes(), viewProjection, viewport, rectMin, rectMax);

    private Dictionary<CollisionPolygon, byte>? _materials;
    private (int Selection, int Shown) _materialsVersion = (-1, -1);
    private int _shownVersion;

    // Materials of these polygons as shown (files not loaded are skipped). Called every frame by the properties panel:
    // computed again only when the selection or the loaded collision changes.
    public Dictionary<CollisionPolygon, byte> MaterialsOf(IReadOnlySet<CollisionPolygon> polygons, int selectionVersion)
    {
        if (_materials is not null && _materialsVersion == (selectionVersion, _shownVersion))
            return _materials;
        var result = new Dictionary<CollisionPolygon, byte>();
        var byPath = polygons.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.Select(p => p.Polygon).ToHashSet());
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !byPath.TryGetValue(file.Path, out var wanted))
                continue;
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                int polygon = shown.Polygons[t];
                if (wanted.Contains(polygon))
                    result.TryAdd(new CollisionPolygon(file.Path, polygon), shown.Materials[t]);
            }
        }
        _materialsVersion = (selectionVersion, _shownVersion);
        return _materials = result;
    }

    // The nearest loaded surface along a ray (world space): its file, where that file is shown (an interior's), the point
    // hit, the polygon and its material; null when the ray hits nothing.
    public (string Path, Matrix4x4 Placement, Vector3 Point, int Polygon, byte Material)? RayHit(Vector3 origin, Vector3 direction)
    {
        (string, Matrix4x4, Vector3, int, byte)? best = null;
        float nearest = float.MaxValue;
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !RayHitsBox(origin, direction, shown.BoundsMin, shown.BoundsMax, nearest))
                continue;
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                var a = shown.Vertices[shown.Indices[t * 3]];
                var b = shown.Vertices[shown.Indices[t * 3 + 1]];
                var c = shown.Vertices[shown.Indices[t * 3 + 2]];
                if (RayTriangle(origin, direction, a, b, c) is not { } distance || distance >= nearest)
                    continue;
                nearest = distance;
                int polygon = t < shown.Polygons.Count ? shown.Polygons[t] : -1;
                best = (file.Path, file.IsInterior ? file.Transform : Matrix4x4.Identity, origin + direction * distance, polygon, shown.Materials[t]);
            }
        }
        return best;
    }

    // The loaded collision corner nearest to point within radius (metres), else null; except: a place left out.
    public Vector3? NearestCorner(Vector3 point, float radius, Vector3? except = null)
    {
        Vector3? best = null;
        float nearest = radius * radius;
        foreach (var meshes in _loaded.Values)
        {
            if (meshes.Shown is not { } shown || Vector3.DistanceSquared(Vector3.Clamp(point, shown.BoundsMin, shown.BoundsMax), point) > nearest)
                continue;
            foreach (var v in shown.Vertices)
            {
                if (v == except)
                    continue;
                float d = Vector3.DistanceSquared(v, point);
                if (d < nearest)
                {
                    nearest = d;
                    best = v;
                }
            }
        }
        return best;
    }

    private static bool RayHitsBox(Vector3 origin, Vector3 direction, Vector3 min, Vector3 max, float within)
    {
        float from = 0f, to = within;
        for (int k = 0; k < 3; k++)
        {
            if (MathF.Abs(direction[k]) < 1e-9f)
            {
                if (origin[k] < min[k] || origin[k] > max[k])
                    return false;
                continue;
            }
            float t0 = (min[k] - origin[k]) / direction[k], t1 = (max[k] - origin[k]) / direction[k];
            from = MathF.Max(from, MathF.Min(t0, t1));
            to = MathF.Min(to, MathF.Max(t0, t1));
            if (from > to)
                return false;
        }
        return true;
    }

    // Distance along the ray to the triangle (both faces), null when it misses.
    private static float? RayTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c)
    {
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-9f)
            return null;
        float inverse = 1f / det;
        var s = origin - a;
        float u = Vector3.Dot(s, p) * inverse;
        if (u < 0f || u > 1f)
            return null;
        var q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(direction, q) * inverse;
        if (v < 0f || u + v > 1f)
            return null;
        float distance = Vector3.Dot(e2, q) * inverse;
        return distance > 0f ? distance : null;
    }

    private Dictionary<CollisionPolygon, (ushort Shown, ushort Game)>? _flags;
    private (int Selection, int Shown) _flagsVersion = (-1, -1);

    // Options (CollisionFlags) of the given loaded polygons: as shown (with the hand changes) and the game's own.
    public Dictionary<CollisionPolygon, (ushort Shown, ushort Game)> FlagsOf(IReadOnlySet<CollisionPolygon> polygons, int selectionVersion)
    {
        if (_flags is not null && _flagsVersion == (selectionVersion, _shownVersion))
            return _flags;
        var result = new Dictionary<CollisionPolygon, (ushort Shown, ushort Game)>();
        var byPath = polygons.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.Select(p => p.Polygon).ToHashSet());
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !byPath.TryGetValue(file.Path, out var wanted))
                continue;
            var game = new Dictionary<int, ushort>();
            if (meshes.Mesh is { } original)
            {
                for (int t = 0; t < original.TriangleCount && t < original.Polygons.Count; t++)
                {
                    if (wanted.Contains(original.Polygons[t]))
                        game.TryAdd(original.Polygons[t], original.FlagsOf(t));
                }
            }
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                int polygon = shown.Polygons[t];
                if (wanted.Contains(polygon))
                {
                    ushort flags = shown.FlagsOf(t);
                    result.TryAdd(new CollisionPolygon(file.Path, polygon), (flags, game.GetValueOrDefault(polygon, flags)));
                }
            }
        }
        _flagsVersion = (selectionVersion, _shownVersion);
        return _flags = result;
    }

    private static readonly Vector4 SelectionColor =new(1f, 0.62f, 0.1f, 0.55f);
    private static readonly Vector4 SelectionEdgeColor = new(1f, 0.85f, 0.3f, 1f);
    private object? _selectionShown;
    private int _selectionVersion = -1;
    private ColorMesh? _selectionSurface;
    private ColorMesh? _selectionEdges;

    private (Vector3 Center, Dictionary<string, Matrix4x4> Placements)? _frame;
    private (int Selection, int Shown) _frameVersion = (-1, -1);

    // The middle of the selected polygons as shown, and where each of their files is shown (the copy of an interior
    // nearest to the camera when there are several); null when none is loaded.
    public (Vector3 Center, Dictionary<string, Matrix4x4> Placements)? SelectionFrame(IReadOnlySet<CollisionPolygon> selection,
        int selectionVersion, Vector3 cameraPosition)
    {
        if (_frameVersion == (selectionVersion, _shownVersion))
            return _frame;
        _frameVersion = (selectionVersion, _shownVersion);
        var byPath = selection.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.Select(p => p.Polygon).ToHashSet());
        var chosen = new Dictionary<string, (Vector3 Min, Vector3 Max, Matrix4x4 Placement, float Distance)>();
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !byPath.TryGetValue(file.Path, out var wanted))
                continue;
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                if (!wanted.Contains(shown.Polygons[t]))
                    continue;
                for (int k = 0; k < 3; k++)
                {
                    var v = shown.Vertices[shown.Indices[t * 3 + k]];
                    min = Vector3.Min(min, v);
                    max = Vector3.Max(max, v);
                }
            }
            if (min.X > max.X)
                continue;
            float distance = Vector3.Distance(cameraPosition, (min + max) / 2);
            if (!chosen.TryGetValue(file.Path, out var best) || distance < best.Distance)
                chosen[file.Path] = (min, max, file.IsInterior ? file.Transform : Matrix4x4.Identity, distance);
        }
        if (chosen.Count == 0)
            return _frame = null;
        var allMin = chosen.Values.Aggregate(new Vector3(float.MaxValue), (m, c) => Vector3.Min(m, c.Min));
        var allMax = chosen.Values.Aggregate(new Vector3(float.MinValue), (m, c) => Vector3.Max(m, c.Max));
        return _frame = ((allMin + allMax) / 2, chosen.ToDictionary(c => c.Key, c => c.Value.Placement));
    }

    // A corner of a selected triangle, where it is shown (world space).
    public readonly record struct ShownCorner(CollisionPolygon Triangle, int Corner, Vector3 Position);

    // Beyond this many selected triangles, no corner is offered (too many points to click).
    public const int MaxCornerTriangles = 100;

    private List<ShownCorner> _corners = [];
    private (int Selection, int Shown) _cornersVersion = (-1, -1);

    // The corners of the selected triangles (polygons drawn as one triangle: not boxes, spheres, capsules), in the copy
    // of their file chosen by SelectionFrame; empty when more than MaxCornerTriangles are selected.
    public IReadOnlyList<ShownCorner> SelectionCorners(IReadOnlySet<CollisionPolygon> selection, int selectionVersion,
        IReadOnlyDictionary<string, Matrix4x4> placements)
    {
        if (_cornersVersion == (selectionVersion, _shownVersion))
            return _corners;
        _cornersVersion = (selectionVersion, _shownVersion);
        _corners = [];
        if (selection.Count > MaxCornerTriangles)
            return _corners;
        var byPath = selection.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.Select(p => p.Polygon).ToHashSet());
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !byPath.TryGetValue(file.Path, out var wanted)
                || !placements.TryGetValue(file.Path, out var placement) || placement != (file.IsInterior ? file.Transform : Matrix4x4.Identity))
                continue;
            var found = new Dictionary<int, int>();
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                int polygon = shown.Polygons[t];
                if (wanted.Contains(polygon))
                    found[polygon] = found.ContainsKey(polygon) ? -1 : t;
            }
            foreach (var (polygon, t) in found)
            {
                if (t < 0)
                    continue;
                for (int k = 0; k < 3; k++)
                    _corners.Add(new ShownCorner(new CollisionPolygon(file.Path, polygon), k, shown.Vertices[shown.Indices[t * 3 + k]]));
            }
        }
        return _corners;
    }

    // The loaded triangles of a file (in the copy shown with this placement) having a corner at point: those a corner
    // moved there takes along.
    public List<(Vector3 A, Vector3 B, Vector3 C)> TrianglesAt(string path, Matrix4x4 placement, Vector3 point)
    {
        var result = new List<(Vector3, Vector3, Vector3)>();
        foreach (var (file, meshes) in _loaded)
        {
            if (meshes.Shown is not { } shown || !string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase)
                || placement != (file.IsInterior ? file.Transform : Matrix4x4.Identity))
                continue;
            for (int t = 0; t < shown.TriangleCount; t++)
            {
                var a = shown.Vertices[shown.Indices[t * 3]];
                var b = shown.Vertices[shown.Indices[t * 3 + 1]];
                var c = shown.Vertices[shown.Indices[t * 3 + 2]];
                if (a == point || b == point || c == point)
                    result.Add((a, b, c));
            }
        }
        return result;
    }

    // The selected polygons, orange with their edges, over the collision; preview: how the handles are moving them.
    public void DrawSelection(ColorRenderer renderer, Matrix4x4 viewProjection, Vector3 cameraPosition,
        IReadOnlySet<CollisionPolygon> selection, int selectionVersion, Matrix4x4? preview = null)
    {
        if (preview is { } moved)
            viewProjection = moved * viewProjection;
        if (_selectionShown is null || selectionVersion != _selectionVersion)
        {
            _selectionShown = new object();
            _selectionVersion = selectionVersion;
            _selectionSurface?.Dispose();
            _selectionEdges?.Dispose();
            _selectionSurface = _selectionEdges = null;
            if (selection.Count > 0)
            {
                var surface = new TriangleBatch();
                var edges = new LineBatch();
                var byPath = selection.GroupBy(p => p.Path).ToDictionary(g => g.Key, g => g.Select(p => p.Polygon).ToHashSet());
                foreach (var (file, meshes) in _loaded)
                {
                    if (meshes.Shown is not { } shown || !byPath.TryGetValue(file.Path, out var wanted))
                        continue;
                    for (int t = 0; t < shown.TriangleCount; t++)
                    {
                        if (!wanted.Contains(shown.Polygons[t]))
                            continue;
                        var a = shown.Vertices[shown.Indices[t * 3]];
                        var b = shown.Vertices[shown.Indices[t * 3 + 1]];
                        var c = shown.Vertices[shown.Indices[t * 3 + 2]];
                        var cross = Vector3.Cross(b - a, c - a);
                        var lift = cross.LengthSquared() > 1e-12f ? Vector3.Normalize(cross) * (SurfaceOffset * 2) : Vector3.Zero;
                        surface.AddTriangle(a + lift, b + lift, c + lift, SelectionColor);
                        edges.AddLine(a + lift, b + lift, SelectionEdgeColor);
                        edges.AddLine(b + lift, c + lift, SelectionEdgeColor);
                        edges.AddLine(c + lift, a + lift, SelectionEdgeColor);
                    }
                }
                _selectionSurface = renderer.CreateMesh(surface);
                _selectionEdges = renderer.CreateMesh(edges);
            }
        }
        if (_selectionSurface is not null)
            renderer.Draw(_selectionSurface, viewProjection, cameraPosition);
        if (_selectionEdges is not null)
            renderer.Draw(_selectionEdges, viewProjection, cameraPosition);
    }

    private void Clear()
    {
        _generation++;
        foreach (var file in _loaded.Values)
            file.Dispose();
        _loaded.Clear();
        _pending.Clear();
        _interiors = [];
        _created = [];
        _editsRevision = -1;
        _interiorFrames = 0;
        Errors.Clear();
        _selectionShown = null;
        _shownVersion++;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _requests.Writer.TryComplete();
        Clear();
        _selectionSurface?.Dispose();
        _selectionEdges?.Dispose();
    }

    private sealed class FileMeshes(ColorMesh?[] surfaces, int triangleCount) : IDisposable
    {
        public static FileMeshes Empty => new([], 0);

        public ColorMesh?[] Surfaces { get; set; } = surfaces;
        public int TriangleCount { get; set; } = triangleCount;

        // Triangles of the game's file (its own space), and as shown (with the hand changes, in world space).
        public CollisionMesh? Mesh { get; init; }
        public CollisionMesh? Shown { get; set; }
        public bool WasEdited { get; set; }

        // The moves the mesh was read with.
        public IReadOnlyList<CollisionMove> Moves { get; init; } = [];

        public void Dispose()
        {
            foreach (var mesh in Surfaces) mesh?.Dispose();
        }
    }
}
