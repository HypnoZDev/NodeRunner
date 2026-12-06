using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Channels;
using NodeRunner.Data.Collisions;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// Streams the navmesh around the camera: tiles within the chosen radius are read on a background thread (nearest
// first), turned into GPU meshes a few per frame, and released when the camera moves away. Tiles are shown with the
// project's changes; their polygons can be picked.
internal sealed class NavMeshLayer : IDisposable
{
    public const float MinRadius = 150f;
    public const float MaxRadius = 1500f;
    public const string OutlinesLayer = "NavMesh.Outlines";

    private const int MaxPendingReads = 8;
    private const int MaxMeshBuildsPerFrame = 2;
    private const float UnloadMargin = 300f;
    private const float SurfaceOffset = 0.03f;
    private const float OutlineOffset = 0.06f;
    private const float SelectionOffset = 0.09f;
    private const float SurfaceAlpha = 0.45f;
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(0.4f, 0.3f, 0.85f));
    private static readonly Vector4 SelectionColor = new(1f, 0.62f, 0.1f, 0.55f);
    private static readonly Vector4 SelectionEdgeColor = new(1f, 0.85f, 0.3f, 1f);

    public static readonly IReadOnlyList<NavMeshSurface> Surfaces = Enum.GetValues<NavMeshSurface>();

    private readonly Dictionary<NavMeshTileKey, LoadedTile> _tiles = new();
    private readonly HashSet<NavMeshTileKey> _pending = new();
    private readonly Channel<(NavMeshTileKey Key, int Generation)> _requests = Channel.CreateUnbounded<(NavMeshTileKey, int)>();
    private readonly ConcurrentQueue<(NavMeshTileKey Key, int Generation, NavMeshFile? File, string? Error)> _results = new();
    private readonly CancellationTokenSource _stop = new();

    private NavMeshCatalog? _catalog;
    private NavMeshSource? _source;
    private volatile int _generation;
    private int _editsRevision = -1;
    // Incremented when the shown polygons change (a tile built, released or changed).
    private int _shownVersion;

    public NavMeshLayer()
    {
        Task.Run(ReadTilesInBackground);
    }

    public static string Label(NavMeshSurface surface) => surface switch
    {
        NavMeshSurface.Pavement => L("Trottoirs et chemins"),
        NavMeshSurface.Road => L("Routes"),
        NavMeshSurface.Ground => L("Sol (terrain, places...)"),
        NavMeshSurface.SteepSlope => L("Pentes raides"),
        NavMeshSurface.Interior => L("Intérieurs"),
        NavMeshSurface.Water => L("Eau"),
        NavMeshSurface.TrainTrack => L("Voies ferrées"),
        _ => surface.ToString(),
    };

    public static Vector4 Color(NavMeshSurface surface) => surface switch
    {
        NavMeshSurface.Pavement => new(0.25f, 0.85f, 0.35f, 1f),
        NavMeshSurface.Road => new(0.55f, 0.58f, 0.65f, 1f),
        NavMeshSurface.Ground => new(0.8f, 0.68f, 0.42f, 1f),
        NavMeshSurface.SteepSlope => new(0.9f, 0.3f, 0.25f, 1f),
        NavMeshSurface.Interior => new(0.65f, 0.45f, 0.95f, 1f),
        NavMeshSurface.Water => new(0.2f, 0.5f, 1f, 1f),
        NavMeshSurface.TrainTrack => new(0.95f, 0.8f, 0.2f, 1f),
        _ => Vector4.One,
    };

    public static string LayerName(NavMeshSurface surface) => "NavMesh." + surface;

    public int LoadedTileCount => _tiles.Count;
    public int PendingTileCount => _pending.Count;
    public int AvailableTileCount => _catalog?.TileCount ?? 0;
    public int TriangleCount => _tiles.Values.Sum(t => t.Meshes.TriangleCount);

    public List<string> Errors { get; } = new();

    // source: where the first version of each tile is read (the project's own file, else the game's); a new source
    // reads every tile again.
    public void Update(WorldLoader loader, ColorRenderer renderer, Vector3 cameraPosition, float radius, bool enabled,
        NavMeshSource source, NavMeshEdits edits)
    {
        if (loader.NavMeshes != _catalog || !ReferenceEquals(source, _source))
        {
            Clear();
            _catalog = loader.NavMeshes;
            _source = source;
        }
        if (_catalog is null)
            return;

        var position = new Vector2(cameraPosition.X, cameraPosition.Y);
        if (enabled)
            RequestTiles(position, radius);

        BuildArrivedTiles(renderer, edits);
        if (edits.Revision != _editsRevision)
        {
            _editsRevision = edits.Revision;
            foreach (var (key, tile) in _tiles)
            {
                if (tile.Base is { } file && (tile.Changed || edits.Changes(key.FileName)))
                    Show(key, tile, file, renderer, edits);
            }
        }
        ReleaseFarTiles(position, enabled ? radius + UnloadMargin : -1f);
    }

    public void Draw(ColorRenderer renderer, Matrix4x4 viewProjection, Vector3 cameraPosition, Func<NavMeshSurface, bool> isVisible, bool outlines)
    {
        // Surfaces first, then outlines, so outlines are never hidden by the translucent surfaces.
        foreach (var tile in _tiles.Values)
        {
            for (int i = 0; i < tile.Meshes.Surfaces.Length; i++)
            {
                if (tile.Meshes.Surfaces[i] is { } mesh && isVisible((NavMeshSurface)i))
                    renderer.Draw(mesh, viewProjection, cameraPosition);
            }
        }

        if (!outlines)
            return;
        foreach (var tile in _tiles.Values)
        {
            for (int i = 0; i < tile.Meshes.Outlines.Length; i++)
            {
                if (tile.Meshes.Outlines[i] is { } mesh && isVisible((NavMeshSurface)i))
                    renderer.Draw(mesh, viewProjection, cameraPosition);
            }
        }
    }

    // The polygons of the visible surfaces seen in a rectangle of the 3D view (pixels from its top left corner).
    public HashSet<NavMeshPolygonRef> Pick(Matrix4x4 viewProjection, Vector2 viewport, Vector2 rectMin, Vector2 rectMax,
        Func<NavMeshSurface, bool> isVisible)
    {
        var meshes = _tiles.Where(t => t.Value.Shown is not null)
            .Select(t => (t.Key.FileName, PickMesh(t.Value.Shown!, isVisible)));
        return CollisionPicker.Pick(meshes, viewProjection, viewport, rectMin, rectMax)
            .Select(p => new NavMeshPolygonRef(p.Path, p.Polygon)).ToHashSet();
    }

    // The polygons of a tile as triangles numbered like their polygon (hidden surfaces left out).
    private static CollisionMesh PickMesh(NavMeshTile tile, Func<NavMeshSurface, bool> isVisible)
    {
        var indices = new List<int>();
        var polygons = new List<int>();
        for (int p = 0; p < tile.Polygons.Count; p++)
        {
            var polygon = tile.Polygons[p];
            if (polygon.IndexCount < 3 || !isVisible(polygon.Surface) || polygon.FirstIndex + polygon.IndexCount > tile.Indices.Count)
                continue;
            for (int i = 1; i < polygon.IndexCount - 1; i++)
            {
                indices.Add(tile.Indices[polygon.FirstIndex]);
                indices.Add(tile.Indices[polygon.FirstIndex + i]);
                indices.Add(tile.Indices[polygon.FirstIndex + i + 1]);
                polygons.Add(p);
            }
        }
        return new CollisionMesh
        {
            BoundsMin = tile.BoundsMin,
            BoundsMax = tile.BoundsMax,
            Vertices = tile.Vertices,
            Indices = indices,
            Materials = new byte[polygons.Count],
            Polygons = polygons,
        };
    }

    // The options of polygons as shown and in the tile's first version; polygons of tiles not loaded are left out.
    public List<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags Shown, NavMeshPolygonFlags Own)> FlagsOf(IEnumerable<NavMeshPolygonRef> polygons)
    {
        var result = new List<(NavMeshPolygonRef, NavMeshPolygonFlags, NavMeshPolygonFlags)>();
        var byName = _tiles.Where(t => t.Value.Base is not null && t.Value.Shown is not null)
            .ToDictionary(t => t.Key.FileName, t => t.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var p in polygons)
        {
            if (!byName.TryGetValue(p.Tile, out var tile) || p.Polygon < 0 || p.Polygon >= tile.Base!.Polygons.Count)
                continue;
            var shown = tile.Shown!.Polygons[p.Polygon];
            result.Add((p, new NavMeshPolygonFlags(shown.Flags0, shown.Flags1, shown.Flags2), NavMeshPolygonFlags.Of(tile.Base.Polygons[p.Polygon])));
        }
        return result;
    }

    // Corners of a shown polygon, or null when its tile is not loaded.
    public IReadOnlyList<Vector3>? CornersOf(NavMeshPolygonRef polygon)
    {
        foreach (var (key, tile) in _tiles)
        {
            if (tile.Shown is { } shown && string.Equals(key.FileName, polygon.Tile, StringComparison.OrdinalIgnoreCase)
                && polygon.Polygon >= 0 && polygon.Polygon < shown.Polygons.Count)
                return shown.PolygonVertices(shown.Polygons[polygon.Polygon]).ToList();
        }
        return null;
    }

    // A vertex of a loaded tile, where it is shown, with its tile's box.
    public readonly record struct ShownVertex(NavMeshVertexRef Vertex, Vector3 Position, Vector3 TileMin, Vector3 TileMax);

    // A polygon drawn while its vertices are dragged: its corners, by number in the list of moved vertices (-1: stays).
    public readonly record struct MovedOutline(Vector3[] Corners, int[] Moved);

    private const float SameVertex = 0.02f;

    // The corners of the selected polygons, once each.
    public List<Vector3> SelectionCorners(IEnumerable<NavMeshPolygonRef> selection)
    {
        var corners = new List<Vector3>();
        var seen = new HashSet<(int, int, int)>();
        foreach (var polygon in selection)
        {
            foreach (var corner in CornersOf(polygon) ?? [])
            {
                if (seen.Add(Cell(corner)))
                    corners.Add(corner);
            }
        }
        return corners;
    }

    // Incremented when the shown polygons change.
    public int ShownVersion => _shownVersion;

    // Every vertex of the loaded tiles at these places (the same corner shared by polygons and by the tile next door),
    // and the polygons that use them.
    public (List<ShownVertex> Vertices, List<MovedOutline> Outlines) VerticesAt(IReadOnlyList<Vector3> places)
    {
        var vertices = new List<ShownVertex>();
        var outlines = new List<MovedOutline>();
        if (places.Count == 0)
            return (vertices, outlines);
        var lo = places.Aggregate(Vector3.Min) - new Vector3(SameVertex);
        var hi = places.Aggregate(Vector3.Max) + new Vector3(SameVertex);
        var grid = new Dictionary<(int, int, int), List<Vector3>>();
        foreach (var place in places)
        {
            var cell = Cell(place);
            if (!grid.TryGetValue(cell, out var list))
                grid[cell] = list = [];
            list.Add(place);
        }
        foreach (var (key, tile) in _tiles)
        {
            if (tile.Shown is not { } shown || shown.BoundsMax.X < lo.X || shown.BoundsMin.X > hi.X
                || shown.BoundsMax.Y < lo.Y || shown.BoundsMin.Y > hi.Y)
                continue;
            var numbers = new Dictionary<int, int>();
            for (int v = 0; v < shown.Vertices.Count; v++)
            {
                var at = shown.Vertices[v];
                if (at.X < lo.X || at.X > hi.X || at.Y < lo.Y || at.Y > hi.Y || !Near(grid, at))
                    continue;
                numbers[v] = vertices.Count;
                vertices.Add(new ShownVertex(new NavMeshVertexRef(key.FileName, v), at, shown.BoundsMin, shown.BoundsMax));
            }
            if (numbers.Count == 0)
                continue;
            foreach (var polygon in shown.Polygons)
            {
                if (polygon.FirstIndex + polygon.IndexCount > shown.Indices.Count)
                    continue;
                var moved = new int[polygon.IndexCount];
                bool any = false;
                for (int k = 0; k < polygon.IndexCount; k++)
                {
                    moved[k] = numbers.TryGetValue(shown.Indices[polygon.FirstIndex + k], out int n) ? n : -1;
                    any |= moved[k] >= 0;
                }
                if (any)
                    outlines.Add(new MovedOutline(shown.PolygonVertices(polygon).ToArray(), moved));
            }
        }
        return (vertices, outlines);
    }

    private static (int, int, int) Cell(Vector3 p) =>
        ((int)MathF.Floor(p.X / SameVertex), (int)MathF.Floor(p.Y / SameVertex), (int)MathF.Floor(p.Z / SameVertex));

    private static bool Near(Dictionary<(int, int, int), List<Vector3>> grid, Vector3 at)
    {
        var (x, y, z) = Cell(at);
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        for (int dz = -1; dz <= 1; dz++)
        {
            if (grid.TryGetValue((x + dx, y + dy, z + dz), out var list)
                && list.Any(p => Vector3.DistanceSquared(p, at) < SameVertex * SameVertex))
                return true;
        }
        return false;
    }

    // Whether a vertex on the side of its tile has the tile next to it loaded (else moving it would open a gap there).
    public bool NeighbourMissing(ShownVertex vertex)
    {
        if (_catalog is null)
            return false;
        var p = vertex.Position;
        foreach (var (onSide, outward) in new[]
        {
            (MathF.Abs(p.X - vertex.TileMin.X) < NavMeshGeometry.BorderTolerance, new Vector2(-1, 0)),
            (MathF.Abs(p.X - vertex.TileMax.X) < NavMeshGeometry.BorderTolerance, new Vector2(1, 0)),
            (MathF.Abs(p.Y - vertex.TileMin.Y) < NavMeshGeometry.BorderTolerance, new Vector2(0, -1)),
            (MathF.Abs(p.Y - vertex.TileMax.Y) < NavMeshGeometry.BorderTolerance, new Vector2(0, 1)),
        })
        {
            if (!onSide)
                continue;
            var key = NavMeshCatalog.TileAt(new Vector2(p.X, p.Y) + outward);
            if (_catalog.Contains(key) && !(_tiles.TryGetValue(key, out var tile) && tile.Shown is not null))
                return true;
        }
        return false;
    }

    private object? _selectionShown;
    private (int Selection, int Shown) _selectionVersion = (-1, -1);
    private ColorMesh? _selectionSurface, _selectionEdges;

    public void DrawSelection(ColorRenderer renderer, Matrix4x4 viewProjection, Vector3 cameraPosition,
        IReadOnlySet<NavMeshPolygonRef> selection, int selectionVersion)
    {
        if (_selectionShown is null || _selectionVersion != (selectionVersion, _shownVersion))
        {
            _selectionShown = new object();
            _selectionVersion = (selectionVersion, _shownVersion);
            _selectionSurface?.Dispose();
            _selectionEdges?.Dispose();
            _selectionSurface = _selectionEdges = null;
            if (selection.Count > 0)
            {
                var surface = new TriangleBatch();
                var edges = new LineBatch();
                var lift = new Vector3(0f, 0f, SelectionOffset);
                foreach (var polygon in selection)
                {
                    if (CornersOf(polygon) is not { Count: >= 2 } corners)
                        continue;
                    for (int i = 1; i < corners.Count - 1; i++)
                        surface.AddTriangle(corners[0] + lift, corners[i] + lift, corners[i + 1] + lift, SelectionColor);
                    for (int i = 0; i < corners.Count; i++)
                        edges.AddLine(corners[i] + lift, corners[(i + 1) % corners.Count] + lift, SelectionEdgeColor);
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

    private void RequestTiles(Vector2 position, float radius)
    {
        foreach (var key in _catalog!.TilesAround(position, radius))
        {
            if (_pending.Count >= MaxPendingReads)
                break;
            if (_tiles.ContainsKey(key) || !_pending.Add(key))
                continue;
            _requests.Writer.TryWrite((key, _generation));
        }
    }

    private void BuildArrivedTiles(ColorRenderer renderer, NavMeshEdits edits)
    {
        for (int built = 0; built < MaxMeshBuildsPerFrame && _results.TryDequeue(out var result);)
        {
            if (result.Generation != _generation)
                continue; // Result of a previous game installation or project.

            _pending.Remove(result.Key);
            var tile = new LoadedTile { Base = result.File };
            _tiles[result.Key] = tile;
            if (result.Error is not null)
            {
                Errors.Add($"{result.Key.FileName} : {result.Error}");
                continue; // Don't retry a damaged file every frame.
            }
            if (result.File is { } file)
            {
                Show(result.Key, tile, file, renderer, edits);
                built++;
            }
        }
    }

    private void Show(NavMeshTileKey key, LoadedTile tile, NavMeshFile file, ColorRenderer renderer, NavMeshEdits edits)
    {
        tile.Changed = edits.Changes(key.FileName);
        tile.Shown = edits.Apply(key.FileName, file).ToTile();
        tile.Meshes.Dispose();
        tile.Meshes = BuildMeshes(tile.Shown, renderer);
        _shownVersion++;
    }

    private void ReleaseFarTiles(Vector2 position, float keepRadius)
    {
        var far = _tiles.Keys
            .Where(k => keepRadius < 0f || Vector2.Distance(NavMeshCatalog.TileCenter(k), position) > keepRadius)
            .ToList();
        foreach (var key in far)
        {
            _tiles[key].Meshes.Dispose();
            _tiles.Remove(key);
            _shownVersion++;
        }
    }

    private static TileMeshes BuildMeshes(NavMeshTile tile, ColorRenderer renderer)
    {
        var surfaces = Surfaces.Select(_ => new TriangleBatch()).ToArray();
        var outlines = Surfaces.Select(_ => new LineBatch()).ToArray();
        var corners = new List<Vector3>(16);

        foreach (var polygon in tile.Polygons)
        {
            corners.Clear();
            corners.AddRange(tile.PolygonVertices(polygon));
            if (corners.Count < 3)
                continue;

            int kind = (int)polygon.Surface;
            var baseColor = Color(polygon.Surface);

            // Simple lighting so slopes and steps are readable: brighter when facing the light.
            float shade = 0.55f + 0.45f * MathF.Abs(Vector3.Dot(Normal(corners), LightDirection));
            var surfaceColor = new Vector4(baseColor.X * shade, baseColor.Y * shade, baseColor.Z * shade, SurfaceAlpha);
            var outlineColor = new Vector4(
                MathF.Min(1f, baseColor.X * 1.2f), MathF.Min(1f, baseColor.Y * 1.2f), MathF.Min(1f, baseColor.Z * 1.2f), 0.9f);

            // Navmesh polygons are convex: a fan from the first corner covers them.
            var up = new Vector3(0f, 0f, SurfaceOffset);
            for (int i = 1; i < corners.Count - 1; i++)
                surfaces[kind].AddTriangle(corners[0] + up, corners[i] + up, corners[i + 1] + up, surfaceColor);

            var lift = new Vector3(0f, 0f, OutlineOffset);
            for (int i = 0; i < corners.Count; i++)
                outlines[kind].AddLine(corners[i] + lift, corners[(i + 1) % corners.Count] + lift, outlineColor);
        }

        return new TileMeshes(
            surfaces.Select(renderer.CreateMesh).ToArray(),
            outlines.Select(renderer.CreateMesh).ToArray(),
            surfaces.Sum(b => b.TriangleCount));
    }

    private static Vector3 Normal(List<Vector3> corners)
    {
        var n = Vector3.Zero;
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            n += new Vector3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
        }
        return n.LengthSquared() > 0f ? Vector3.Normalize(n) : Vector3.UnitZ;
    }

    private async Task ReadTilesInBackground()
    {
        try
        {
            await foreach (var (key, generation) in _requests.Reader.ReadAllAsync(_stop.Token))
            {
                var catalog = _catalog;
                var source = _source;
                if (generation != _generation || catalog is null || source is null)
                    continue;
                try
                {
                    _results.Enqueue((key, generation, source.Read(catalog, key), null));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) // Any error would stop the loop for good.
                {
                    if (ex is not (InvalidDataException or IOException))
                        Diagnostics.ErrorLog.Add(L("Navmesh"), ex);
                    _results.Enqueue((key, generation, null, ex.Message));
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
        foreach (var tile in _tiles.Values)
            tile.Meshes.Dispose();
        _tiles.Clear();
        _pending.Clear();
        Errors.Clear();
        _editsRevision = -1;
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

    private sealed class LoadedTile
    {
        // The tile's first version, and as shown (with the project's changes); null when unreadable.
        public NavMeshFile? Base { get; init; }
        public NavMeshTile? Shown { get; set; }
        public bool Changed { get; set; }
        public TileMeshes Meshes { get; set; } = TileMeshes.Empty;
    }

    private sealed class TileMeshes(ColorMesh?[] surfaces, ColorMesh?[] outlines, int triangleCount) : IDisposable
    {
        public static readonly TileMeshes Empty = new([], [], 0);

        public ColorMesh?[] Surfaces { get; } = surfaces;
        public ColorMesh?[] Outlines { get; } = outlines;
        public int TriangleCount { get; } = triangleCount;

        public void Dispose()
        {
            foreach (var mesh in Surfaces) mesh?.Dispose();
            foreach (var mesh in Outlines) mesh?.Dispose();
        }
    }
}
