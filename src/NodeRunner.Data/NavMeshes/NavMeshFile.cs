using System.Numerics;

namespace NodeRunner.Data.NavMeshes;

// Everything a navmesh file (.ynv) holds, as stored: positions stay quantized and flags raw, so a file read then
// written again is unchanged.
public sealed class NavMeshFile
{
    // Limits of the format: a neighbour is named by its polygon number on 14 bits, and by its area through a list of
    // 32 areas at most.
    public const int MaxPolygons = 0x3FFF;
    public const int MaxAdjacentAreas = 32;

    // The file's type word; the game has two builds of the format, with their own list type words.
    public required uint TypeTag { get; init; }
    public required uint ContentFlags { get; set; }
    public required uint NameHash { get; set; }
    public required int AreaId { get; set; }

    // Size of the box the vertices are fractions of; its minimum corner is the sector tree's.
    public required Vector3 Size { get; set; }

    public required List<Vertex> Vertices { get; init; }
    public required List<ushort> Indices { get; init; }
    // One per index: what lies beyond the edge from that corner to the next one of its polygon.
    public required List<Edge> Edges { get; init; }
    public required List<uint> AdjacentAreas { get; init; }
    public required List<Polygon> Polygons { get; init; }
    public required Sector SectorTree { get; set; }
    public required List<Portal> Portals { get; init; }
    public required List<ushort> PortalLinks { get; init; }

    public Vector3 Min => SectorTree.Min;
    public bool IsVehicleMesh => (ContentFlags & 4) != 0;

    public Vector3 PositionOf(Vertex vertex) => Min + new Vector3(vertex.X, vertex.Y, vertex.Z) / ushort.MaxValue * Size;

    public IEnumerable<Sector> AllSectors()
    {
        var stack = new Stack<Sector>();
        stack.Push(SectorTree);
        while (stack.Count > 0)
        {
            var sector = stack.Pop();
            yield return sector;
            for (int i = sector.Children.Count - 1; i >= 0; i--)
                stack.Push(sector.Children[i]);
        }
    }

    // The same file with other polygons (the other lists are shared).
    public NavMeshFile WithPolygons(List<Polygon> polygons) => new()
    {
        TypeTag = TypeTag,
        ContentFlags = ContentFlags,
        NameHash = NameHash,
        AreaId = AreaId,
        Size = Size,
        Vertices = Vertices,
        Indices = Indices,
        Edges = Edges,
        AdjacentAreas = AdjacentAreas,
        Polygons = polygons,
        SectorTree = SectorTree,
        Portals = Portals,
        PortalLinks = PortalLinks,
    };

    public NavMeshTile ToTile() => new()
    {
        AreaId = AreaId,
        BoundsMin = Min,
        BoundsMax = Min + Size,
        Vertices = Vertices.Select(PositionOf).ToList(),
        Indices = Indices,
        Polygons = Polygons.Select(p => new NavMeshPolygon(p.FirstIndex, p.IndexCount, p.Flags0, p.Flags1, p.Flags2)).ToList(),
        IsVehicleMesh = IsVehicleMesh,
    };

    public readonly record struct Vertex(ushort X, ushort Y, ushort Z);

    // Two words naming the polygon across the edge (area slot, polygon number) and how it can be crossed.
    public readonly record struct Edge(uint First, uint Second);

    // A box in quarter metres.
    public readonly record struct Box(short MinX, short MaxX, short MinY, short MaxY, short MinZ, short MaxZ);

    public readonly record struct Polygon(ushort Flags0, int IndexCount, int FirstIndex, ushort AreaId, Box Cell,
        uint Flags1, uint Flags2, uint PartFlags);

    // A cover point or other marked spot, in fractions of the tile's box.
    public readonly record struct Point(ushort X, ushort Y, ushort Z, byte Angle, byte Type);

    // A special link between two polygons (climb, drop...).
    public readonly record struct Portal(byte Type, byte Angle, ushort Flags, Vertex From, Vertex To,
        ushort FromPolygon1, ushort FromPolygon2, ushort ToPolygon1, ushort ToPolygon2, uint AreaFlags);

    // A square of the quadtree the game searches polygons with; only leaves hold polygon numbers and points.
    public sealed class Sector
    {
        public required Vector3 Min { get; set; }
        public required Vector3 Max { get; set; }
        public required Box Cell { get; set; }
        public SectorData? Data { get; set; }
        public List<Sector> Children { get; init; } = [];
    }

    public sealed class SectorData
    {
        public required uint FirstPoint { get; set; }
        public required List<ushort> PolygonIds { get; init; }
        public required List<Point> Points { get; init; }
    }
}
