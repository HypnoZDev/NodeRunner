using System.Numerics;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.Data.Native.NavMeshes;

// reader for navmesh files (.ynv).
public sealed class YnvReader : INavMeshReader
{
    internal const int HeaderSize = 0x170;

    // Header fields (after the 16-byte resource file base).
    internal const int ContentFlagsOffset = 0x10;
    internal const int VersionOffset = 0x14;
    internal const int TransformOffset = 0x20;
    internal const int BoundsSizeOffset = 0x60;
    internal const int VerticesListOffset = 0x70;
    internal const int IndicesListOffset = 0x80;
    internal const int EdgesListOffset = 0x88;
    internal const int IndexCountOffset = 0x90;
    internal const int AdjacentAreasOffset = 0x94;
    internal const int PolygonsListOffset = 0x118;
    internal const int SectorTreeOffset = 0x120;
    internal const int PortalsOffset = 0x128;
    internal const int PortalLinksOffset = 0x130;
    internal const int CountsOffset = 0x138;
    internal const int AreaIdOffset = 0x140;
    internal const int NameHashOffset = 0x160;

    internal const int VertexSize = 6;   // 3 x ushort, fraction of the tile bounds
    internal const int IndexSize = 2;
    internal const int EdgeSize = 8;
    internal const int PolygonSize = 48;
    internal const int SectorSize = 0x60;
    internal const int SectorDataSize = 0x20;
    internal const int PointSize = 8;
    internal const int PortalSize = 28;

    // A "list" is split into parts: header { item count at 0x08, parts pointer at 0x10, part start numbers at 0x18,
    // part count at 0x20 }, each part { items pointer, item count } (16 bytes).
    internal const int ListSize = 0x30;
    internal const int ListPartSize = 16;

    public NavMeshTile Read(ReadOnlySpan<byte> data) => ReadFile(data).ToTile();

    NavMeshFile INavMeshReader.ReadFile(ReadOnlySpan<byte> data) => ReadFile(data);

    public static NavMeshFile ReadFile(ReadOnlySpan<byte> data)
    {
        var res = new ResourceData(data);
        if (res.Length < HeaderSize)
            throw new InvalidDataException("Fichier .ynv trop court.");

        var vertices = new List<NavMeshFile.Vertex>();
        ReadList(res, VerticesListOffset, VertexSize, "les sommets", (r, o) => vertices.Add(ReadVertex(r, o)));

        var indices = new List<ushort>();
        ReadList(res, IndicesListOffset, IndexSize, "les indices", (r, o) => indices.Add(r.UInt16(o)));

        var edges = new List<NavMeshFile.Edge>();
        ReadList(res, EdgesListOffset, EdgeSize, "les bords", (r, o) => edges.Add(new(r.UInt32(o), r.UInt32(o + 4))));

        var polygons = new List<NavMeshFile.Polygon>();
        ReadList(res, PolygonsListOffset, PolygonSize, "les polygones", (r, o) => polygons.Add(new(
            Flags0: r.UInt16(o),
            IndexCount: r.UInt16(o + 2) >> 5,
            FirstIndex: r.UInt16(o + 4),
            AreaId: r.UInt16(o + 6),
            Cell: ReadBox(r, o + 0x18),
            Flags1: r.UInt32(o + 0x24),
            Flags2: r.UInt32(o + 0x28),
            PartFlags: r.UInt32(o + 0x2C))));

        int areaCount = (int)Math.Min(res.UInt32(AdjacentAreasOffset), NavMeshFile.MaxAdjacentAreas);
        var areas = new List<uint>();
        for (int i = 0; i < areaCount; i++)
            areas.Add(res.UInt32(AdjacentAreasOffset + 4 + i * 4));

        var portals = new List<NavMeshFile.Portal>();
        int portalCount = (int)res.UInt32(CountsOffset + 0x14);
        if (portalCount > 0)
        {
            int at = res.ResolveArray(res.UInt64(PortalsOffset), portalCount, PortalSize, "les liens spéciaux");
            for (int i = 0; i < portalCount; i++)
            {
                int o = at + i * PortalSize;
                portals.Add(new(res.Byte(o), res.Byte(o + 1), res.UInt16(o + 2), ReadVertex(res, o + 4), ReadVertex(res, o + 10),
                    res.UInt16(o + 16), res.UInt16(o + 18), res.UInt16(o + 20), res.UInt16(o + 22), res.UInt32(o + 24)));
            }
        }

        var links = new List<ushort>();
        int linkCount = (int)res.UInt32(CountsOffset + 0x18);
        if (linkCount > 0)
        {
            int at = res.ResolveArray(res.UInt64(PortalLinksOffset), linkCount, 2, "les liens des polygones");
            for (int i = 0; i < linkCount; i++)
                links.Add(res.UInt16(at + i * 2));
        }

        return new NavMeshFile
        {
            TypeTag = res.UInt32(0),
            ContentFlags = res.UInt32(ContentFlagsOffset),
            NameHash = res.UInt32(NameHashOffset),
            AreaId = (int)res.UInt32(AreaIdOffset),
            Size = ReadVector3(res, BoundsSizeOffset),
            Vertices = vertices,
            Indices = indices,
            Edges = edges,
            AdjacentAreas = areas,
            Polygons = polygons,
            // Vertex positions are relative to the minimum corner stored at the root of the sector tree.
            SectorTree = ReadSector(res, res.UInt64(SectorTreeOffset), 0),
            Portals = portals,
            PortalLinks = links,
        };
    }

    private const int MaxSectorDepth = 8;

    private static NavMeshFile.Sector ReadSector(ResourceData res, ulong pointer, int depth)
    {
        int o = res.ResolveArray(pointer, 1, SectorSize, "l'arbre de secteurs");
        var sector = new NavMeshFile.Sector
        {
            Min = ReadVector3(res, o),
            Max = ReadVector3(res, o + 0x10),
            Cell = ReadBox(res, o + 0x20),
        };

        ulong dataPointer = res.UInt64(o + 0x2C);
        if (dataPointer != 0)
        {
            int d = res.ResolveArray(dataPointer, 1, SectorDataSize, "l'arbre de secteurs");
            int polygonCount = res.UInt16(d + 0x18), pointCount = res.UInt16(d + 0x1A);
            var ids = new List<ushort>(polygonCount);
            if (polygonCount > 0)
            {
                int at = res.ResolveArray(res.UInt64(d + 8), polygonCount, 2, "l'arbre de secteurs");
                for (int i = 0; i < polygonCount; i++)
                    ids.Add(res.UInt16(at + i * 2));
            }
            var points = new List<NavMeshFile.Point>(pointCount);
            if (pointCount > 0)
            {
                int at = res.ResolveArray(res.UInt64(d + 0x10), pointCount, PointSize, "les points");
                for (int i = 0; i < pointCount; i++)
                {
                    int p = at + i * PointSize;
                    points.Add(new(res.UInt16(p), res.UInt16(p + 2), res.UInt16(p + 4), res.Byte(p + 6), res.Byte(p + 7)));
                }
            }
            sector.Data = new NavMeshFile.SectorData { FirstPoint = res.UInt32(d), PolygonIds = ids, Points = points };
        }

        for (int k = 0; k < 4; k++)
        {
            ulong child = res.UInt64(o + 0x34 + k * 8);
            if (child == 0)
                continue;
            if (depth >= MaxSectorDepth)
                throw new InvalidDataException("Arbre de secteurs du .ynv trop profond.");
            sector.Children.Add(ReadSector(res, child, depth + 1));
        }
        return sector;
    }

    private delegate void ItemReader(ResourceData data, int offset);

    private static void ReadList(ResourceData res, int pointerOffset, int itemSize, string what, ItemReader read)
    {
        ulong listPointer = res.UInt64(pointerOffset);
        if (listPointer == 0)
            return;

        int list = res.ResolveArray(listPointer, 1, ListSize, what);
        int partCount = (int)res.UInt32(list + 0x20);
        int parts = res.ResolveArray(res.UInt64(list + 0x10), partCount, ListPartSize, what);

        for (int p = 0; p < partCount; p++)
        {
            int part = parts + p * ListPartSize;
            int count = (int)res.UInt32(part + 8);
            int items = res.ResolveArray(res.UInt64(part), count, itemSize, what);
            for (int i = 0; i < count; i++)
                read(res, items + i * itemSize);
        }
    }

    private static NavMeshFile.Vertex ReadVertex(ResourceData res, int o) => new(res.UInt16(o), res.UInt16(o + 2), res.UInt16(o + 4));

    private static NavMeshFile.Box ReadBox(ResourceData res, int o) =>
        new(res.Int16(o), res.Int16(o + 2), res.Int16(o + 4), res.Int16(o + 6), res.Int16(o + 8), res.Int16(o + 10));

    private static Vector3 ReadVector3(ResourceData res, int offset) => new(
        BitConverter.UInt32BitsToSingle(res.UInt32(offset)),
        BitConverter.UInt32BitsToSingle(res.UInt32(offset + 4)),
        BitConverter.UInt32BitsToSingle(res.UInt32(offset + 8)));
}
