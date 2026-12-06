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

// The navmesh changes of a project, by tile: the options given to polygons and the vertices moved. Saved next to the project (navmesh.json);
// each changed tile is written again from its first version with these values.
public sealed class NavMeshEdits
{
    public const string FileName = "navmesh.json";
    private const int Format = 2;

    private readonly Dictionary<string, Dictionary<int, NavMeshPolygonFlags>> _tiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<int, Vector3>> _moves = new(StringComparer.OrdinalIgnoreCase);

    public int Revision { get; private set; }

    public IReadOnlyCollection<string> Tiles => _tiles.Keys.Union(_moves.Keys, StringComparer.OrdinalIgnoreCase).ToList();

    public bool IsEmpty => _tiles.Count == 0 && _moves.Count == 0;

    public bool Changes(string tile) => _tiles.ContainsKey(tile) || _moves.ContainsKey(tile);

    public Vector3? PositionOf(NavMeshVertexRef vertex) =>
        _moves.TryGetValue(vertex.Tile, out var vertices) && vertices.TryGetValue(vertex.Vertex, out var at) ? at : null;

    // Null: the vertex goes back to its place in the tile.
    public void SetPosition(NavMeshVertexRef vertex, Vector3? position)
    {
        if (position is { } value)
        {
            if (!_moves.TryGetValue(vertex.Tile, out var vertices))
                _moves[vertex.Tile] = vertices = [];
            vertices[vertex.Vertex] = value;
        }
        else if (_moves.TryGetValue(vertex.Tile, out var vertices) && vertices.Remove(vertex.Vertex) && vertices.Count == 0)
            _moves.Remove(vertex.Tile);
        Revision++;
    }

    public NavMeshPolygonFlags? FlagsOf(NavMeshPolygonRef polygon) =>
        _tiles.TryGetValue(polygon.Tile, out var polygons) && polygons.TryGetValue(polygon.Polygon, out var flags) ? flags : null;

    // Null: the polygon keeps the tile's own options.
    public void SetFlags(NavMeshPolygonRef polygon, NavMeshPolygonFlags? flags)
    {
        if (flags is { } value)
        {
            if (!_tiles.TryGetValue(polygon.Tile, out var polygons))
                _tiles[polygon.Tile] = polygons = [];
            polygons[polygon.Polygon] = value;
        }
        else if (_tiles.TryGetValue(polygon.Tile, out var polygons) && polygons.Remove(polygon.Polygon) && polygons.Count == 0)
            _tiles.Remove(polygon.Tile);
        Revision++;
    }

    // The tile with these changes (polygons beyond its list are left out: the tile changed under the project).
    public NavMeshFile Apply(string tile, NavMeshFile file)
    {
        if (_moves.TryGetValue(tile, out var moves))
            file = NavMeshGeometry.MoveVertices(file, moves);
        if (!_tiles.TryGetValue(tile, out var polygons))
            return file;
        var list = file.Polygons.ToList();
        foreach (var (index, flags) in polygons)
        {
            if (index >= 0 && index < list.Count)
                list[index] = list[index] with { Flags0 = flags.Flags0, Flags1 = flags.Flags1, Flags2 = flags.Flags2 };
        }
        return file.WithPolygons(list);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format, _tiles.ToDictionary(
        t => t.Key, t => t.Value.OrderBy(p => p.Key).Select(p => new SavedPolygon(p.Key, p.Value.Flags0, p.Value.Flags1, p.Value.Flags2)).ToList()),
        _moves.Count == 0 ? null : _moves.ToDictionary(t => t.Key,
            t => t.Value.OrderBy(v => v.Key).Select(v => new SavedVertex(v.Key, v.Value.X, v.Value.Y, v.Value.Z)).ToList())),
        JsonOptions);

    public static NavMeshEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new NavMeshEdits();
        foreach (var (tile, polygons) in saved.Tiles ?? [])
        {
            if (polygons is { Count: > 0 })
                edits._tiles[tile] = polygons.ToDictionary(p => p.Polygon, p => new NavMeshPolygonFlags(p.Flags0, p.Flags1, p.Flags2));
        }
        foreach (var (tile, vertices) in saved.Vertices ?? [])
        {
            if (vertices is { Count: > 0 })
                edits._moves[tile] = vertices.ToDictionary(v => v.Vertex, v => new Vector3(v.X, v.Y, v.Z));
        }
        return edits;
    }

    private sealed record SavedEdits(int Format, Dictionary<string, List<SavedPolygon>>? Tiles,
        Dictionary<string, List<SavedVertex>>? Vertices = null);

    private sealed record SavedVertex(int Vertex, float X, float Y, float Z);

    private sealed record SavedPolygon(int Polygon, ushort Flags0, uint Flags1, uint Flags2);
}
