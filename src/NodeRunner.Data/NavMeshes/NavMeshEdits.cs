using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.NavMeshes;

// A polygon of a navmesh tile, by the tile's file name (navmesh[X][Y].ynv) and its number in the file.
public readonly record struct NavMeshPolygonRef(string Tile, int Polygon);

// A vertex of a navmesh tile, by its number in the file.
public readonly record struct NavMeshVertexRef(string Tile, int Vertex);

// The option words of a polygon, as stored.
public readonly record struct NavMeshPolygonFlags(ushort Flags0, uint Flags1, uint Flags2)
{
    public static NavMeshPolygonFlags Of(NavMeshFile.Polygon polygon) => new(polygon.Flags0, polygon.Flags1, polygon.Flags2);

    public bool Has(NavMeshOption option) => option.Word() == 0 ? (Flags0 & option.Mask()) != 0 : (Flags1 & option.Mask()) != 0;

    public NavMeshPolygonFlags With(NavMeshOption option, bool on)
    {
        uint mask = option.Mask();
        return option.Word() == 0
            ? this with { Flags0 = (ushort)(on ? Flags0 | mask : Flags0 & ~mask) }
            : this with { Flags1 = on ? Flags1 | mask : Flags1 & ~mask };
    }
}

// The options of a polygon whose meaning is known (from community research on the format).
public enum NavMeshOption
{
    Pavement,
    Road,
    Water,
    ShallowWater,
    Interior,
    SteepSlope,
    TrainTrack,
    FlatGround,
    Underground,
}

public static class NavMeshOptions
{
    public static int Word(this NavMeshOption option) => option switch
    {
        NavMeshOption.Pavement or NavMeshOption.Water or NavMeshOption.SteepSlope or NavMeshOption.Underground => 0,
        _ => 1,
    };

    public static uint Mask(this NavMeshOption option) => option switch
    {
        NavMeshOption.Pavement => 0x0004,
        NavMeshOption.Underground => 0x0008,
        NavMeshOption.SteepSlope => 0x0040,
        NavMeshOption.Water => 0x0080,
        NavMeshOption.Interior => 0x0040,
        NavMeshOption.FlatGround => 0x0200,
        NavMeshOption.Road => 0x0400,
        NavMeshOption.TrainTrack => 0x1000,
        NavMeshOption.ShallowWater => 0x2000,
        _ => 0,
    };
}

// A polygon added to a tile: its corners (vertex numbers of the tile, the added ones after the tile's own) and options.
public sealed record NavMeshAddedPolygon(IReadOnlyList<int> Vertices, NavMeshPolygonFlags Flags);

// One side of a polygon: from its corner Corner to the next one.
public readonly record struct NavMeshEdgeRef(string Tile, int Polygon, int Corner);

// What lies across a side: a polygon of a tile (this one or one next to it), or nothing (Polygon -1).
public readonly record struct NavMeshLinkTarget(string Tile, int Polygon)
{
    public static NavMeshLinkTarget Nothing => new("", -1);
    public bool IsNothing => Polygon < 0;
}

// The navmesh changes of a project, by tile: options given to polygons, vertices moved or added, polygons added or
// deleted, and what lies across their sides. Saved next to the project (navmesh.json); each changed tile is written
// again from its first version with these values. Polygons and vertices keep their numbers in the tile's first
// version, the added ones coming after (the written file numbers them again).
public sealed class NavMeshEdits
{
    public const string FileName = "navmesh.json";
    private const int Format = 3;
    private const int NoPolygon = 0x3FFF;
    private const uint NothingWord = ((uint)NoPolygon << 5) | 1;

    private sealed class TileChanges
    {
        public Dictionary<int, NavMeshPolygonFlags> Flags { get; } = [];
        public Dictionary<int, Vector3> Positions { get; } = [];
        public HashSet<int> Deleted { get; } = [];
        public Dictionary<int, NavMeshAddedPolygon> Added { get; } = [];
        public Dictionary<(int Polygon, int Corner), NavMeshLinkTarget> Links { get; } = [];
        // Polygons of the tile's first version, known once polygons are added or deleted.
        public int? BasePolygons { get; set; }

        public bool IsEmpty => Flags.Count == 0 && Positions.Count == 0 && Deleted.Count == 0 && Added.Count == 0 && Links.Count == 0;
        public bool Renumbers => Deleted.Count > 0 || Added.Count > 0;
    }

    private readonly Dictionary<string, TileChanges> _tiles = new(StringComparer.OrdinalIgnoreCase);

    public int Revision { get; private set; }

    // The tiles to write: the changed ones, and the ones next to a tile whose polygons are numbered again (their links
    // into it change).
    public IReadOnlyCollection<string> Tiles
    {
        get
        {
            if (_tilesRevision == Revision && _tilesShown is { } known)
                return known;
            var names = new HashSet<string>(_tiles.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, changes) in _tiles)
            {
                if (changes.Renumbers && NavMeshCatalog.KeyOf(name) is { } key)
                {
                    foreach (var next in Neighbours(key))
                        names.Add(next.FileName);
                }
            }
            _tilesRevision = Revision;
            return _tilesShown = names;
        }
    }

    private HashSet<string>? _tilesShown;
    private int _tilesRevision = -1;

    public bool IsEmpty => _tiles.Count == 0;

    // Whether the tile is shown differently (a tile only written for its links is not).
    public bool Changes(string tile) => Tiles.Contains(tile);

    // Whether the tile has changes of its own (else it is only written for its links into a tile next to it).
    public bool HasOwnChanges(string tile) => _tiles.ContainsKey(tile);

    private TileChanges? Of(string tile) => _tiles.GetValueOrDefault(tile);

    private TileChanges For(string tile)
    {
        if (!_tiles.TryGetValue(tile, out var changes))
            _tiles[tile] = changes = new TileChanges();
        return changes;
    }

    private void Changed(string tile)
    {
        if (_tiles.TryGetValue(tile, out var changes) && changes.IsEmpty)
            _tiles.Remove(tile);
        Revision++;
    }

    public NavMeshPolygonFlags? FlagsOf(NavMeshPolygonRef polygon) =>
        Of(polygon.Tile)?.Flags.TryGetValue(polygon.Polygon, out var flags) == true ? flags : null;

    // Null: the polygon keeps the tile's own options.
    public void SetFlags(NavMeshPolygonRef polygon, NavMeshPolygonFlags? flags)
    {
        if (flags is { } value)
            For(polygon.Tile).Flags[polygon.Polygon] = value;
        else
            Of(polygon.Tile)?.Flags.Remove(polygon.Polygon);
        Changed(polygon.Tile);
    }

    public Vector3? PositionOf(NavMeshVertexRef vertex) =>
        Of(vertex.Tile)?.Positions.TryGetValue(vertex.Vertex, out var at) == true ? at : null;

    // Null: the vertex goes back to its place in the tile (an added vertex is gone).
    public void SetPosition(NavMeshVertexRef vertex, Vector3? position)
    {
        if (position is { } value)
            For(vertex.Tile).Positions[vertex.Vertex] = value;
        else
            Of(vertex.Tile)?.Positions.Remove(vertex.Vertex);
        Changed(vertex.Tile);
    }

    public bool IsDeleted(NavMeshPolygonRef polygon) => Of(polygon.Tile)?.Deleted.Contains(polygon.Polygon) == true;

    // basePolygons: polygons of the tile's first version (the tiles next to it number their links with it).
    public void SetDeleted(NavMeshPolygonRef polygon, bool deleted, int basePolygons)
    {
        if (deleted)
        {
            var changes = For(polygon.Tile);
            changes.BasePolygons = basePolygons;
            changes.Deleted.Add(polygon.Polygon);
        }
        else
            Of(polygon.Tile)?.Deleted.Remove(polygon.Polygon);
        Changed(polygon.Tile);
    }

    public NavMeshAddedPolygon? AddedOf(NavMeshPolygonRef polygon) => Of(polygon.Tile)?.Added.GetValueOrDefault(polygon.Polygon);

    public void SetAdded(NavMeshPolygonRef polygon, NavMeshAddedPolygon? added, int basePolygons)
    {
        if (added is not null)
        {
            var changes = For(polygon.Tile);
            changes.BasePolygons = basePolygons;
            changes.Added[polygon.Polygon] = added;
        }
        else
            Of(polygon.Tile)?.Added.Remove(polygon.Polygon);
        Changed(polygon.Tile);
    }

    public NavMeshLinkTarget? LinkOf(NavMeshEdgeRef edge) =>
        Of(edge.Tile)?.Links.TryGetValue((edge.Polygon, edge.Corner), out var target) == true ? target : null;

    // Null: the side keeps what the tile says lies across it.
    public void SetLink(NavMeshEdgeRef edge, NavMeshLinkTarget? target)
    {
        if (target is { } value)
            For(edge.Tile).Links[(edge.Polygon, edge.Corner)] = value;
        else
            Of(edge.Tile)?.Links.Remove((edge.Polygon, edge.Corner));
        Changed(edge.Tile);
    }

    // Numbers for a new polygon / vertex of a tile whose first version has that many.
    public int NextPolygon(string tile, int basePolygons) =>
        Math.Max(basePolygons, (Of(tile)?.Added.Keys.DefaultIfEmpty(-1).Max() ?? -1) + 1);

    public int NextVertex(string tile, int baseVertices) =>
        Math.Max(baseVertices, (Of(tile)?.Positions.Keys.DefaultIfEmpty(-1).Max() ?? -1) + 1);

    // The number a polygon gets in the written tile, or null when deleted or unknown.
    public int? WrittenNumber(string tile, int polygon, int basePolygons)
    {
        if (Of(tile) is not { Renumbers: true } changes)
            return polygon < basePolygons ? polygon : null;
        if (changes.Deleted.Contains(polygon))
            return null;
        if (polygon < basePolygons)
            return polygon - changes.Deleted.Count(d => d < polygon && d < basePolygons);
        if (!changes.Added.ContainsKey(polygon))
            return null;
        return basePolygons - changes.Deleted.Count(d => d < basePolygons) + changes.Added.Keys.Count(a => a < polygon);
    }

    // Same, for a tile next door whose first version is not at hand: from what was remembered of it.
    private int? WrittenNumberElsewhere(string tile, int polygon)
    {
        if (Of(tile) is not { Renumbers: true } changes)
            return polygon;
        return changes.BasePolygons is { } count ? WrittenNumber(tile, polygon, count) : null;
    }

    // The tile with these changes, with the number in the changes of each written polygon and vertex.
    public (NavMeshFile File, int[] Polygons, int[] Vertices) ApplyWithNumbers(string tile, NavMeshFile file)
    {
        var changes = Of(tile);
        int baseVertices = file.Vertices.Count, basePolygons = file.Polygons.Count;
        if (changes is null && !Changes(tile))
            return (file, Enumerable.Range(0, basePolygons).ToArray(), Enumerable.Range(0, baseVertices).ToArray());
        changes ??= new TileChanges();

        var vertexNumbers = Enumerable.Range(0, baseVertices)
            .Concat(changes.Positions.Keys.Where(v => v >= baseVertices).Order()).ToArray();
        var writtenVertex = new Dictionary<int, int>();
        for (int i = baseVertices; i < vertexNumbers.Length; i++)
            writtenVertex[vertexNumbers[i]] = i;
        int VertexAt(int number) => number < baseVertices ? number : writtenVertex.TryGetValue(number, out int i) ? i : -1;

        var polygonNumbers = Enumerable.Range(0, basePolygons).Where(p => !changes.Deleted.Contains(p))
            .Concat(changes.Added.Keys.Where(a => a >= basePolygons && !changes.Deleted.Contains(a)).Order()).ToList();
        var written = new Dictionary<int, int>();
        for (int i = 0; i < polygonNumbers.Count; i++)
            written[polygonNumbers[i]] = i;

        uint ownArea = (uint)file.AreaId;
        int? WrittenIn(string other, int polygon) =>
            string.Equals(other, tile, StringComparison.OrdinalIgnoreCase)
                ? written.TryGetValue(polygon, out int w) ? w : null
                : WrittenNumberElsewhere(other, polygon);

        NavMeshFile.Edge Remap(NavMeshFile.Edge edge)
        {
            uint id = (edge.First >> 5) & NoPolygon;
            uint slot = edge.First & 0x1F;
            if (id == NoPolygon || slot >= file.AdjacentAreas.Count)
                return edge;
            uint area = file.AdjacentAreas[(int)slot];
            string other = area == ownArea ? tile : TileOfArea(area);
            if (WrittenIn(other, (int)id) is not { } to)
                return new NavMeshFile.Edge(NothingWord, NothingWord);
            return to == id ? edge : new NavMeshFile.Edge(WithPolygon(edge.First, to), WithPolygon(edge.Second, to));
        }

        NavMeshFile.Edge Link(NavMeshLinkTarget target)
        {
            if (target.IsNothing || NavMeshCatalog.KeyOf(target.Tile) is not { } key)
                return new NavMeshFile.Edge(NothingWord, NothingWord);
            int slot = file.AdjacentAreas.IndexOf((uint)AreaOf(key));
            if (slot < 0 || WrittenIn(target.Tile, target.Polygon) is not { } to)
                return new NavMeshFile.Edge(NothingWord, NothingWord);
            uint word = (uint)slot | ((uint)to << 5);
            return new NavMeshFile.Edge(word, word);
        }

        var indices = new List<ushort>();
        var edges = new List<NavMeshFile.Edge>();
        var polygons = new List<NavMeshFile.Polygon>();
        var added = new List<int>();
        foreach (int number in polygonNumbers)
        {
            NavMeshFile.Polygon polygon;
            int first = indices.Count;
            if (number < basePolygons)
            {
                polygon = file.Polygons[number];
                for (int k = 0; k < polygon.IndexCount; k++)
                {
                    indices.Add(file.Indices[polygon.FirstIndex + k]);
                    edges.Add(Remap(file.Edges[polygon.FirstIndex + k]));
                }
            }
            else
            {
                var shape = changes.Added[number];
                polygon = new NavMeshFile.Polygon(shape.Flags.Flags0, shape.Vertices.Count, 0, (ushort)file.AreaId, default,
                    shape.Flags.Flags1, shape.Flags.Flags2, 0);
                foreach (int v in shape.Vertices)
                {
                    int at = VertexAt(v);
                    if (at < 0)
                        throw new InvalidDataException($"{tile} : sommet {v} inconnu.");
                    indices.Add((ushort)at);
                    edges.Add(new NavMeshFile.Edge(NothingWord, NothingWord));
                }
                added.Add(polygons.Count);
            }
            if (changes.Flags.TryGetValue(number, out var flags))
                polygon = polygon with { Flags0 = flags.Flags0, Flags1 = flags.Flags1, Flags2 = flags.Flags2 };
            for (int k = 0; k < polygon.IndexCount; k++)
            {
                if (changes.Links.TryGetValue((number, k), out var target))
                    edges[first + k] = Link(target);
            }
            polygons.Add(polygon with { FirstIndex = first });
        }

        var vertices = file.Vertices.ToList();
        vertices.AddRange(Enumerable.Repeat(default(NavMeshFile.Vertex), vertexNumbers.Length - baseVertices));
        var tree = Renumbered(file.SectorTree, written);
        var portals = file.Portals.Select(p => p with
        {
            FromPolygon1 = PortalPolygon(p.FromPolygon1, written),
            FromPolygon2 = PortalPolygon(p.FromPolygon2, written),
            ToPolygon1 = PortalPolygon(p.ToPolygon1, written),
            ToPolygon2 = PortalPolygon(p.ToPolygon2, written),
        }).ToList();
        var result = new NavMeshFile
        {
            TypeTag = file.TypeTag,
            ContentFlags = file.ContentFlags,
            NameHash = file.NameHash,
            AreaId = file.AreaId,
            Size = file.Size,
            Vertices = vertices,
            Indices = indices,
            Edges = edges,
            AdjacentAreas = file.AdjacentAreas,
            Polygons = polygons,
            SectorTree = tree,
            Portals = portals,
            PortalLinks = file.PortalLinks,
        };
        var moves = new Dictionary<int, Vector3>();
        foreach (var (number, at) in changes.Positions)
        {
            int index = VertexAt(number);
            if (index >= 0)
                moves[index] = at;
        }
        return (NavMeshGeometry.MoveVertices(result, moves, added), polygonNumbers.ToArray(), vertexNumbers);
    }

    public NavMeshFile Apply(string tile, NavMeshFile file) => ApplyWithNumbers(tile, file).File;

    private static uint WithPolygon(uint word, int polygon) => (word & ~((uint)NoPolygon << 5)) | ((uint)polygon << 5);

    private static ushort PortalPolygon(ushort polygon, Dictionary<int, int> written) =>
        polygon == NoPolygon || polygon == ushort.MaxValue ? polygon
            : written.TryGetValue(polygon, out int to) ? (ushort)to : (ushort)NoPolygon;

    private static NavMeshFile.Sector Renumbered(NavMeshFile.Sector sector, Dictionary<int, int> written) => new()
    {
        Min = sector.Min,
        Max = sector.Max,
        Cell = sector.Cell,
        Data = sector.Data is { } data
            ? new NavMeshFile.SectorData
            {
                FirstPoint = data.FirstPoint,
                PolygonIds = data.PolygonIds.Where(id => written.ContainsKey(id)).Select(id => (ushort)written[id]).Order().ToList(),
                Points = [.. data.Points],
            }
            : null,
        Children = sector.Children.Select(c => Renumbered(c, written)).ToList(),
    };

    // A tile's area number: its square counted in tiles of 150 m, rows of 100.
    public static int AreaOf(NavMeshTileKey key) => key.Y / 3 * 100 + key.X / 3;

    public static string TileOfArea(uint area) => new NavMeshTileKey((int)(area % 100) * 3, (int)(area / 100) * 3).FileName;

    public static IEnumerable<NavMeshTileKey> Neighbours(NavMeshTileKey key) =>
    [
        key with { X = key.X - 3 }, key with { X = key.X + 3 }, key with { Y = key.Y - 3 }, key with { Y = key.Y + 3 },
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format,
        Saved(c => c.Flags.Count > 0, c => c.Flags.OrderBy(p => p.Key).Select(p => new SavedPolygon(p.Key, p.Value.Flags0, p.Value.Flags1, p.Value.Flags2)).ToList()),
        Saved(c => c.Positions.Count > 0, c => c.Positions.OrderBy(v => v.Key).Select(v => new SavedVertex(v.Key, v.Value.X, v.Value.Y, v.Value.Z)).ToList()),
        Saved(c => c.Deleted.Count > 0, c => c.Deleted.Order().ToList()),
        Saved(c => c.Added.Count > 0, c => c.Added.OrderBy(a => a.Key)
            .Select(a => new SavedAdded(a.Key, [.. a.Value.Vertices], a.Value.Flags.Flags0, a.Value.Flags.Flags1, a.Value.Flags.Flags2)).ToList()),
        Saved(c => c.Links.Count > 0, c => c.Links.OrderBy(l => l.Key)
            .Select(l => new SavedLink(l.Key.Polygon, l.Key.Corner, l.Value.Tile, l.Value.Polygon)).ToList()),
        Saved(c => c.BasePolygons is not null, c => c.BasePolygons!.Value)),
        JsonOptions);

    private Dictionary<string, T>? Saved<T>(Func<TileChanges, bool> has, Func<TileChanges, T> value)
    {
        var saved = _tiles.Where(t => has(t.Value)).ToDictionary(t => t.Key, t => value(t.Value));
        return saved.Count == 0 ? null : saved;
    }

    public static NavMeshEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new NavMeshEdits();
        foreach (var (tile, polygons) in saved.Tiles ?? [])
        {
            foreach (var p in polygons ?? [])
                edits.For(tile).Flags[p.Polygon] = new NavMeshPolygonFlags(p.Flags0, p.Flags1, p.Flags2);
        }
        foreach (var (tile, vertices) in saved.Vertices ?? [])
        {
            foreach (var v in vertices ?? [])
                edits.For(tile).Positions[v.Vertex] = new Vector3(v.X, v.Y, v.Z);
        }
        foreach (var (tile, deleted) in saved.Deleted ?? [])
        {
            foreach (int p in deleted ?? [])
                edits.For(tile).Deleted.Add(p);
        }
        foreach (var (tile, added) in saved.Added ?? [])
        {
            foreach (var a in added ?? [])
                edits.For(tile).Added[a.Polygon] = new NavMeshAddedPolygon(a.Vertices ?? [], new NavMeshPolygonFlags(a.Flags0, a.Flags1, a.Flags2));
        }
        foreach (var (tile, links) in saved.Links ?? [])
        {
            foreach (var l in links ?? [])
                edits.For(tile).Links[(l.Polygon, l.Corner)] = new NavMeshLinkTarget(l.Tile ?? "", l.To);
        }
        foreach (var (tile, count) in saved.BasePolygons ?? [])
            edits.For(tile).BasePolygons = count;
        foreach (var name in edits._tiles.Where(t => t.Value.IsEmpty).Select(t => t.Key).ToList())
            edits._tiles.Remove(name);
        return edits;
    }

    private sealed record SavedEdits(int Format, Dictionary<string, List<SavedPolygon>>? Tiles,
        Dictionary<string, List<SavedVertex>>? Vertices = null, Dictionary<string, List<int>>? Deleted = null,
        Dictionary<string, List<SavedAdded>>? Added = null, Dictionary<string, List<SavedLink>>? Links = null,
        Dictionary<string, int>? BasePolygons = null);

    private sealed record SavedPolygon(int Polygon, ushort Flags0, uint Flags1, uint Flags2);

    private sealed record SavedVertex(int Vertex, float X, float Y, float Z);

    private sealed record SavedAdded(int Polygon, List<int>? Vertices, ushort Flags0, uint Flags1, uint Flags2);

    private sealed record SavedLink(int Polygon, int Corner, string? Tile, int To);
}
