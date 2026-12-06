using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.Resources;
using static NodeRunner.Data.Native.NavMeshes.YnvReader;

namespace NodeRunner.Data.Native.NavMeshes;

// Builds a whole .ynv resource from a NavMeshFile, with the layout YnvReader reads.
public static class YnvWriter
{
    private const int Version = 2;
    private const uint NotANumber = 0x7F800001;
    private const int MaxPartBytes = 0x4000;

    // The list type words follow the file's own, at fixed distances in both builds of the format.
    private const uint VerticesTag = 0x110, IndicesTag = 0xF0, EdgesTag = 0x100, PolygonsTag = 0xE0;

    public static byte[] Write(NavMeshFile file)
    {
        Check(file);
        var builder = new ResourceBuilder();
        var root = builder.Add(HeaderSize);
        root.U32(0x00, file.TypeTag);
        root.U32(0x04, 1);
        root.U32(ContentFlagsOffset, file.ContentFlags);
        root.U32(VersionOffset, 0x00010011);
        // Identity, the fourth column (and corner) not a number.
        for (int i = 0; i < 4; i++)
        {
            if (i < 3)
                root.F32(TransformOffset + i * 20, 1f);
            root.U32(TransformOffset + i * 16 + 12, NotANumber);
        }
        root.Vec3(BoundsSizeOffset, file.Size);
        root.U32(BoundsSizeOffset + 12, NotANumber);

        uint bytes = 0;
        bytes += List(builder, root, VerticesListOffset, file.TypeTag + VerticesTag, file.Vertices, VertexSize,
            (b, o, v) => WriteVertex(b, o, v));
        bytes += List(builder, root, IndicesListOffset, file.TypeTag + IndicesTag, file.Indices, IndexSize,
            (b, o, i) => b.U16(o, i));
        bytes += List(builder, root, EdgesListOffset, file.TypeTag + EdgesTag, file.Edges, EdgeSize,
            (b, o, e) => { b.U32(o, e.First); b.U32(o + 4, e.Second); });
        const int perPart = MaxPartBytes / PolygonSize;
        int number = 0;
        bytes += List(builder, root, PolygonsListOffset, file.TypeTag + PolygonsTag, file.Polygons, PolygonSize, (b, o, p) =>
        {
            b.U16(o, p.Flags0);
            b.U16(o + 2, p.IndexCount << 5);
            b.U16(o + 4, p.FirstIndex);
            b.U16(o + 6, p.AreaId);
            WriteBox(b, o + 0x18, p.Cell);
            b.U32(o + 0x24, p.Flags1);
            b.U32(o + 0x28, p.Flags2);
            // Bits 4-11 hold the number of the list part the polygon is stored in.
            b.U32(o + 0x2C, p.PartFlags & ~0xFF0u | (uint)(number++ / perPart) << 4);
        });
        root.U32(IndexCountOffset, (uint)file.Indices.Count);

        root.U32(AdjacentAreasOffset, (uint)file.AdjacentAreas.Count);
        for (int i = 0; i < file.AdjacentAreas.Count; i++)
            root.U32(AdjacentAreasOffset + 4 + i * 4, file.AdjacentAreas[i]);

        uint points = 0;
        builder.Pointer(root, SectorTreeOffset, Sector(builder, file.SectorTree, ref bytes, ref points));

        if (file.Portals.Count > 0)
        {
            var block = builder.Add(file.Portals.Count * PortalSize);
            for (int i = 0; i < file.Portals.Count; i++)
            {
                var p = file.Portals[i];
                int o = i * PortalSize;
                block.U8(o, p.Type);
                block.U8(o + 1, p.Angle);
                block.U16(o + 2, p.Flags);
                WriteVertex(block, o + 4, p.From);
                WriteVertex(block, o + 10, p.To);
                block.U16(o + 16, p.FromPolygon1);
                block.U16(o + 18, p.FromPolygon2);
                block.U16(o + 20, p.ToPolygon1);
                block.U16(o + 22, p.ToPolygon2);
                block.U32(o + 24, p.AreaFlags);
            }
            builder.Pointer(root, PortalsOffset, block);
            bytes += (uint)(file.Portals.Count * PortalSize);
        }
        if (file.PortalLinks.Count > 0)
        {
            var block = builder.Add(file.PortalLinks.Count * 2);
            for (int i = 0; i < file.PortalLinks.Count; i++)
                block.U16(i * 2, file.PortalLinks[i]);
            builder.Pointer(root, PortalLinksOffset, block);
        }

        root.U32(CountsOffset, (uint)file.Vertices.Count);
        root.U32(CountsOffset + 4, (uint)file.Polygons.Count);
        root.U32(AreaIdOffset, (uint)file.AreaId);
        root.U32(CountsOffset + 0x0C, bytes);
        root.U32(CountsOffset + 0x10, points);
        root.U32(CountsOffset + 0x14, (uint)file.Portals.Count);
        root.U32(CountsOffset + 0x18, (uint)file.PortalLinks.Count);
        root.U32(NameHashOffset, file.NameHash);
        return builder.Build(Version);
    }

    private static void Check(NavMeshFile file)
    {
        if (file.Polygons.Count > NavMeshFile.MaxPolygons)
            throw new InvalidDataException($"navmesh {file.AreaId} : plus de {NavMeshFile.MaxPolygons} polygones");
        if (file.AdjacentAreas.Count > NavMeshFile.MaxAdjacentAreas)
            throw new InvalidDataException($"navmesh {file.AreaId} : plus de {NavMeshFile.MaxAdjacentAreas} zones voisines");
        if (file.Vertices.Count > ushort.MaxValue + 1 || file.Indices.Count > ushort.MaxValue + 1)
            throw new InvalidDataException($"navmesh {file.AreaId} : trop de sommets");
        if (file.Edges.Count != file.Indices.Count)
            throw new InvalidDataException($"navmesh {file.AreaId} : un bord par coin de polygone attendu");
        foreach (var p in file.Polygons)
            if (p.FirstIndex + p.IndexCount > file.Indices.Count || p.IndexCount > 0x7FF)
                throw new InvalidDataException($"navmesh {file.AreaId} : polygone hors de la liste des coins");
        foreach (int index in file.Indices)
            if (index >= file.Vertices.Count)
                throw new InvalidDataException($"navmesh {file.AreaId} : coin hors de la liste des sommets");
    }

    private delegate void ItemWriter<T>(ResourceBuilder.Block block, int offset, T item);

    // Items are split in parts of at most 16 KB, as in the game's files; returns the bytes of the items.
    private static uint List<T>(ResourceBuilder builder, ResourceBuilder.Block root, int at, uint tag, List<T> items, int itemSize,
        ItemWriter<T> write)
    {
        var list = builder.Add(ListSize);
        list.U32(0x00, tag);
        list.U32(0x04, 1);
        list.U32(0x08, (uint)items.Count);
        builder.Pointer(root, at, list);

        int perPart = MaxPartBytes / itemSize;
        int partCount = (items.Count + perPart - 1) / perPart;
        list.U32(0x20, (uint)partCount);
        if (partCount == 0)
            return 0;

        var parts = builder.Add(partCount * ListPartSize);
        var starts = builder.Add(partCount * 4);
        builder.Pointer(list, 0x10, parts);
        builder.Pointer(list, 0x18, starts);
        for (int p = 0; p < partCount; p++)
        {
            int first = p * perPart, count = Math.Min(perPart, items.Count - first);
            var block = builder.Add(count * itemSize);
            for (int i = 0; i < count; i++)
                write(block, i * itemSize, items[first + i]);
            builder.Pointer(parts, p * ListPartSize, block);
            parts.U32(p * ListPartSize + 8, (uint)count);
            starts.U32(p * 4, (uint)first);
        }
        return (uint)(items.Count * itemSize);
    }

    private static ResourceBuilder.Block Sector(ResourceBuilder builder, NavMeshFile.Sector sector, ref uint bytes, ref uint points)
    {
        if (sector.Children.Count > 4)
            throw new InvalidDataException("secteur de navmesh à plus de 4 parties");
        var block = builder.Add(SectorSize);
        block.Vec3(0x00, sector.Min);
        block.U32(0x0C, NotANumber);
        block.Vec3(0x10, sector.Max);
        block.U32(0x1C, NotANumber);
        WriteBox(block, 0x20, sector.Cell);
        bytes += SectorSize;

        if (sector.Data is { } data)
        {
            if (data.PolygonIds.Count > ushort.MaxValue || data.Points.Count > ushort.MaxValue)
                throw new InvalidDataException("secteur de navmesh trop rempli");
            var d = builder.Add(SectorDataSize);
            d.U32(0x00, data.FirstPoint);
            d.U16(0x18, data.PolygonIds.Count);
            d.U16(0x1A, data.Points.Count);
            if (data.PolygonIds.Count > 0)
            {
                var ids = builder.Add(data.PolygonIds.Count * 2);
                for (int i = 0; i < data.PolygonIds.Count; i++)
                    ids.U16(i * 2, data.PolygonIds[i]);
                builder.Pointer(d, 0x08, ids);
            }
            if (data.Points.Count > 0)
            {
                var list = builder.Add(data.Points.Count * PointSize);
                for (int i = 0; i < data.Points.Count; i++)
                {
                    var p = data.Points[i];
                    int o = i * PointSize;
                    list.U16(o, p.X);
                    list.U16(o + 2, p.Y);
                    list.U16(o + 4, p.Z);
                    list.U8(o + 6, p.Angle);
                    list.U8(o + 7, p.Type);
                }
                builder.Pointer(d, 0x10, list);
            }
            builder.Pointer(block, 0x2C, d);
            bytes += (uint)(SectorDataSize + data.PolygonIds.Count * 2 + data.Points.Count * PointSize);
            points += (uint)data.Points.Count;
        }

        for (int k = 0; k < sector.Children.Count; k++)
            builder.Pointer(block, 0x34 + k * 8, Sector(builder, sector.Children[k], ref bytes, ref points));
        return block;
    }

    private static void WriteVertex(ResourceBuilder.Block block, int o, NavMeshFile.Vertex v)
    {
        block.U16(o, v.X);
        block.U16(o + 2, v.Y);
        block.U16(o + 4, v.Z);
    }

    private static void WriteBox(ResourceBuilder.Block block, int o, NavMeshFile.Box box)
    {
        block.U16(o, box.MinX);
        block.U16(o + 2, box.MaxX);
        block.U16(o + 4, box.MinY);
        block.U16(o + 6, box.MaxY);
        block.U16(o + 8, box.MinZ);
        block.U16(o + 10, box.MaxZ);
    }
}
