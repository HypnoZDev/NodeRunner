using System.Numerics;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.NavMeshes;
using NodeRunner.Data.Native.Resources;
using Xunit;

namespace NodeRunner.Tests;

public sealed class YnvWriterTests
{
    // A strip of quads along X (4 corners each, all on one row of vertices), so the lists need several parts.
    private static NavMeshFile Strip(int quads)
    {
        var vertices = new List<NavMeshFile.Vertex>();
        for (int i = 0; i <= quads; i++)
        {
            ushort x = (ushort)(i * 60);
            vertices.Add(new(x, 0, 100));
            vertices.Add(new(x, 500, 120));
        }
        var indices = new List<ushort>();
        var edges = new List<NavMeshFile.Edge>();
        var polygons = new List<NavMeshFile.Polygon>();
        for (int q = 0; q < quads; q++)
        {
            int first = indices.Count;
            indices.AddRange([(ushort)(q * 2), (ushort)(q * 2 + 2), (ushort)(q * 2 + 3), (ushort)(q * 2 + 1)]);
            for (int k = 0; k < 4; k++)
                edges.Add(new((uint)(q * 32 + k), 0x3FFF << 5));
            polygons.Add(new(Flags0: 4, IndexCount: 4, FirstIndex: first, AreaId: 2512, Cell: new(-8, 8, -4, 4, 0, 6),
                Flags1: 0x400u | (uint)q, Flags2: 0x10000u, PartFlags: 3u << 12));
        }
        var leaves = Enumerable.Range(0, 4).Select(i => new NavMeshFile.Sector
        {
            Min = new(i, 0, 0),
            Max = new(i + 1, 1, 5),
            Cell = new((short)i, (short)(i + 1), 0, 1, 0, 5),
            Data = new NavMeshFile.SectorData
            {
                FirstPoint = (uint)i,
                PolygonIds = i == 3 ? [] : [(ushort)i, (ushort)(i + 1)],
                Points = i == 1 ? [new(10, 20, 30, 64, 2)] : [],
            },
        }).ToList();
        return new NavMeshFile
        {
            TypeTag = 0x40620808,
            ContentFlags = 9,
            NameHash = 0x85CB3561,
            AreaId = 2512,
            Size = new Vector3(150, 150, 40),
            Vertices = vertices,
            Indices = indices,
            Edges = edges,
            AdjacentAreas = [2512, 2513],
            Polygons = polygons,
            SectorTree = new NavMeshFile.Sector { Min = new(-150, 300, -10), Max = new(0, 450, 30), Cell = new(-600, 0, 1200, 1800, -40, 120), Children = leaves },
            Portals = [new(2, 90, 0, new(1, 2, 3), new(4, 5, 6), 0, 0, 1, 1, 2512u | 2512u << 14)],
            PortalLinks = [1, 0],
        };
    }

    [Fact]
    public void A_file_written_then_read_back_is_the_same()
    {
        var file = Strip(800);

        var back = YnvReader.ReadFile(ResourceFile.Read(YnvWriter.Write(file)).Content);

        Assert.Equal(file.TypeTag, back.TypeTag);
        Assert.Equal(file.ContentFlags, back.ContentFlags);
        Assert.Equal(file.NameHash, back.NameHash);
        Assert.Equal(file.AreaId, back.AreaId);
        Assert.Equal(file.Size, back.Size);
        Assert.Equal(file.Vertices, back.Vertices);
        Assert.Equal(file.Indices, back.Indices);
        Assert.Equal(file.Edges, back.Edges);
        Assert.Equal(file.AdjacentAreas, back.AdjacentAreas);
        Assert.Equal(file.Portals, back.Portals);
        Assert.Equal(file.PortalLinks, back.PortalLinks);
        Assert.Equal(file.Min, back.Min);
        var sectors = file.AllSectors().ToList();
        var backSectors = back.AllSectors().ToList();
        Assert.Equal(sectors.Count, backSectors.Count);
        for (int i = 0; i < sectors.Count; i++)
        {
            Assert.Equal((sectors[i].Min, sectors[i].Max, sectors[i].Cell), (backSectors[i].Min, backSectors[i].Max, backSectors[i].Cell));
            Assert.Equal(sectors[i].Data?.FirstPoint, backSectors[i].Data?.FirstPoint);
            Assert.Equal(sectors[i].Data?.PolygonIds ?? [], backSectors[i].Data?.PolygonIds ?? []);
            Assert.Equal(sectors[i].Data?.Points ?? [], backSectors[i].Data?.Points ?? []);
        }
        // Polygons come back with the number of the list part they are stored in (341 per part).
        for (int i = 0; i < file.Polygons.Count; i++)
            Assert.Equal(file.Polygons[i] with { PartFlags = file.Polygons[i].PartFlags | (uint)(i / 341) << 4 }, back.Polygons[i]);
    }

    [Fact]
    public void The_tile_shown_in_the_3D_view_keeps_its_positions()
    {
        var file = Strip(2);

        var tile = new YnvReader().Read(ResourceFile.Read(YnvWriter.Write(file)).Content);

        Assert.Equal(new Vector3(-150, 300, -10), tile.BoundsMin);
        Assert.Equal(new Vector3(0, 450, 30), tile.BoundsMax);
        Assert.Equal(file.Min + new Vector3(60, 500, 120) / ushort.MaxValue * file.Size, tile.Vertices[3]);
        Assert.Equal([2, 4, 5, 3], tile.PolygonVertices(tile.Polygons[1]).Select(v => tile.Vertices.ToList().IndexOf(v)));
        Assert.True(tile.Polygons[0].IsRoad && tile.Polygons[0].IsPavement);
    }

    [Fact]
    public void A_file_beyond_the_limits_of_the_format_is_refused()
    {
        var file = Strip(2);
        file.Indices[0] = 999;
        Assert.Throws<InvalidDataException>(() => YnvWriter.Write(file));

        var tooMany = Strip(2);
        tooMany.AdjacentAreas.AddRange(Enumerable.Repeat(1u, NavMeshFile.MaxAdjacentAreas));
        Assert.Throws<InvalidDataException>(() => YnvWriter.Write(tooMany));
    }
}
