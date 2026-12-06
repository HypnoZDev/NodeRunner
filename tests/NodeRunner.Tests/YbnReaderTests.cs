using System.Buffers.Binary;
using System.Numerics;
using NodeRunner.Data.Native.Collisions;

namespace NodeRunner.Tests;

// A collision file built in memory: a composite holding a geometry with a search tree (3 triangles, placed 100 m
// along X) and a lone box.
public class YbnReaderTests
{
    private const int Composite = 0x000, ChildPointers = 0x200, Transforms = 0x240, ChildBoxes = 0x2C0, ChildFlags = 0x300;
    private const int Geometry = 0x400, Polygons = 0x600, Vertices = 0x640, Materials = 0x680, PolygonMaterials = 0x6A0;
    private const int Tree = 0x700, TreeNodes = 0x780, TreeTrees = 0x7E0, Box = 0x800;

    [Fact]
    public void Read_PlacesTrianglesAndKeepsPolygonNumbers()
    {
        var mesh = YbnReader.Read(Build())!;

        Assert.Equal(3 + 12, mesh.TriangleCount);
        Assert.Equal([0, 1, 2], mesh.Polygons.Take(3));
        Assert.All(mesh.Polygons.Skip(3), p => Assert.Equal(-1, p));
        Assert.Equal([7, 9, 7], mesh.Materials.Take(3));
        Assert.Equal(new Vector3(101, 0, 0), mesh.Vertices[mesh.Indices[1]]);
        Assert.Equal(4, mesh.Materials[3]);
    }

    [Fact]
    public void Flags_AreReadAndChangedPerPolygon()
    {
        var source = Build();
        source[Materials + 3] = 0x02; // the first material entry (polygons 0 and 2): not climbable
        var mesh = YbnReader.Read(source)!;
        Assert.Equal([2, 0, 2], mesh.Flags.Take(3).Select(f => (int)f));

        var flags = new Dictionary<int, ushort> { [2] = (ushort)(NodeRunner.Data.Collisions.CollisionFlags.ShootThrough | NodeRunner.Data.Collisions.CollisionFlags.NoDecal) };
        var (data, _) = YbnReader.Edit(source, 0, new HashSet<int>(), new Dictionary<int, byte>(), flags: flags);
        var back = YbnReader.Read(data)!;

        Assert.Equal([2, 0, 0x108], back.Flags.Take(3).Select(f => (int)f));
        Assert.Equal([7, 9, 7], back.Materials.Take(3));
    }

    [Fact]
    public void AddedTriangles_AreWrittenOutsideTheOldExtentWithTheirMaterial()
    {
        var source = Build();
        var before = YbnReader.Read(source)!;
        var added = new NodeRunner.Data.Collisions.PlacedTriangle(0, new Vector3(5, 5, 2), new Vector3(7, 5, 2), new Vector3(5, 8, 2), 33,
            NodeRunner.Data.Collisions.CollisionFlags.Stairs);
        var (data, _) = YbnReader.Edit(source, 0, new HashSet<int>(), new Dictionary<int, byte>(), added: [added]);
        var mesh = YbnReader.Read(data)!;

        Assert.Equal(before.TriangleCount + 1, mesh.TriangleCount);
        int t = Enumerable.Range(0, mesh.TriangleCount).Single(i => mesh.Materials[i] == 33);
        var corners = new[] { mesh.Vertices[mesh.Indices[t * 3]], mesh.Vertices[mesh.Indices[t * 3 + 1]], mesh.Vertices[mesh.Indices[t * 3 + 2]] };
        foreach (var expected in new[] { added.A, added.B, added.C })
            Assert.Contains(corners, c => Vector3.Distance(c, expected) < 0.01f);
        Assert.Equal(NodeRunner.Data.Collisions.CollisionFlags.Stairs, mesh.FlagsOf(t));
        Assert.True(mesh.BoundsMax.X >= 7f - 0.01f && mesh.BoundsMax.Y >= 8f - 0.01f);
        // The old triangles are still where they were.
        Assert.Contains(mesh.Vertices, v => Vector3.Distance(v, new Vector3(101, 0, 0)) < 0.01f);
    }

    [Fact]
    public void RemovePolygons_KeepsTheOthersWithAValidTree()
    {
        var data = YbnReader.RemovePolygons(Build(), new HashSet<int> { 1 });
        var mesh = YbnReader.Read(data)!;

        Assert.Equal(2 + 12, mesh.TriangleCount);
        Assert.Equal([7, 7], mesh.Materials.Take(2));
        Assert.Equal(2u, U32(data, Geometry + 0xD4));
        // Neighbour links: the link to the removed triangle is gone, none points past the end.
        for (int p = 0; p < 2; p++)
        {
            for (int edge = 10; edge <= 14; edge += 2)
            {
                ushort neighbour = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Polygons + p * 16 + edge));
                Assert.True(neighbour == 0xFFFF || neighbour < 2);
            }
        }
        // One leaf holding both triangles, one tree.
        Assert.Equal(1u, U32(data, Tree + 0x08));
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(TreeNodes + 12)));
        Assert.Equal((short)2, BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(TreeNodes + 14)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Tree + 0x78)));
    }

    [Fact]
    public void RemovePolygons_DropsAGeometryLeftEmpty()
    {
        var data = YbnReader.RemovePolygons(Build(), new HashSet<int> { 0, 1, 2 });
        var mesh = YbnReader.Read(data)!;

        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Composite + 0xA0)));
        Assert.Equal(12, mesh.TriangleCount);
        Assert.All(mesh.Polygons, p => Assert.Equal(-1, p));
        // The box keeps its own placement (the shared transform array was packed once).
        Assert.Equal(new Vector3(-1), mesh.BoundsMin);
        Assert.Equal(new Vector3(1), mesh.BoundsMax);
    }

    [Fact]
    public void AddedShapes_AreWrittenAsTheGameStoresThem()
    {
        var source = Build();
        var before = YbnReader.Read(source)!;
        var edit = new NodeRunner.Data.Collisions.CollisionFileEdit
        {
            Added =
            [
                NodeRunner.Data.Collisions.CollisionTriangle.Box(new Vector3(104, 2, 1), new Vector3(0.7f, 0.7f, 0), new Vector3(-0.35f, 0.35f, 0),
                    new Vector3(0, 0, 1), 40, 0),
                NodeRunner.Data.Collisions.CollisionTriangle.Sphere(new Vector3(98, -3, 0.5f), 0.5f, 41, 0),
                NodeRunner.Data.Collisions.CollisionTriangle.Capsule(new Vector3(102, 6, 0.25f), new Vector3(102, 6, 3), 0.25f, 42,
                    NodeRunner.Data.Collisions.CollisionFlags.NotClimbable),
            ],
        };
        var added = edit.AddedNow().ToList();
        var (data, _) = YbnReader.Edit(source, 0, new HashSet<int>(), new Dictionary<int, byte>(), added: added);
        var mesh = YbnReader.Read(data)!;
        // As shown before writing: the same shapes, built from what was written.
        var expected = edit.Apply(before);

        Assert.Equal(expected.TriangleCount, mesh.TriangleCount);
        foreach (byte material in new byte[] { 40, 41, 42 })
        {
            var (min, max) = Extent(mesh, material);
            var (expectedMin, expectedMax) = Extent(expected, material);
            Assert.True(Vector3.Distance(min, expectedMin) < 0.01f && Vector3.Distance(max, expectedMax) < 0.01f, $"{material}: {min} {max} / {expectedMin} {expectedMax}");
        }
        int capsule = Enumerable.Range(0, mesh.TriangleCount).First(t => mesh.Materials[t] == 42);
        Assert.Equal(NodeRunner.Data.Collisions.CollisionFlags.NotClimbable, mesh.FlagsOf(capsule));
        // The geometry's box (its own space, 100 m back along X) holds the round shapes whole, radius included.
        Assert.True(ReadVector(data, Geometry + 0x30).X <= -2.5f + 0.01f);
    }

    [Fact]
    public void NewFile_HoldsTheShapesWithTheirMaterialsAndOptions()
    {
        var edit = new NodeRunner.Data.Collisions.CollisionFileEdit
        {
            Created = true,
            Added =
            [
                NodeRunner.Data.Collisions.CollisionTriangle.Of(new(200, 300, 30), new(204, 300, 30), new(200, 305, 31), 12, 0),
                NodeRunner.Data.Collisions.CollisionTriangle.Box(new Vector3(210, 300, 31), new Vector3(1, 0, 0), new Vector3(0, 2, 0), new Vector3(0, 0, 1), 40,
                    NodeRunner.Data.Collisions.CollisionFlags.NotClimbable),
                NodeRunner.Data.Collisions.CollisionTriangle.Sphere(new Vector3(195, 298, 30.5f), 0.5f, 41, 0),
                NodeRunner.Data.Collisions.CollisionTriangle.Capsule(new Vector3(202, 310, 30.3f), new Vector3(202, 310, 34), 0.3f, 42, 0),
            ],
        };
        var bytes = NewCollisionFile.Build(edit.AddedNow().ToList())!;
        var (_, content) = NodeRunner.Data.Native.Resources.ResourceFile.Read(bytes);
        var mesh = YbnReader.Read(content)!;
        var expected = edit.Apply(new NodeRunner.Data.Collisions.CollisionMesh
        {
            BoundsMin = Vector3.Zero, BoundsMax = Vector3.Zero, Vertices = [], Indices = [], Materials = [],
        });

        Assert.Equal(expected.TriangleCount, mesh.TriangleCount);
        foreach (byte material in new byte[] { 12, 40, 41, 42 })
        {
            var (min, max) = Extent(mesh, material);
            var (expectedMin, expectedMax) = Extent(expected, material);
            Assert.True(Vector3.Distance(min, expectedMin) < 0.01f && Vector3.Distance(max, expectedMax) < 0.01f, $"{material}: {min} {max} / {expectedMin} {expectedMax}");
        }
        int box = Enumerable.Range(0, mesh.TriangleCount).First(t => mesh.Materials[t] == 40);
        Assert.Equal(NodeRunner.Data.Collisions.CollisionFlags.NotClimbable, mesh.FlagsOf(box));
        // Its box is the one of its shapes only (not stretched to the origin).
        Assert.True(expected.BoundsMin.X > 190f && expected.BoundsMin.Z > 29f);
        Assert.Null(NewCollisionFile.Build([]));
    }

    private static (Vector3 Min, Vector3 Max) Extent(NodeRunner.Data.Collisions.CollisionMesh mesh, byte material)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            if (mesh.Materials[t] != material)
                continue;
            for (int k = 0; k < 3; k++)
            {
                min = Vector3.Min(min, mesh.Vertices[mesh.Indices[t * 3 + k]]);
                max = Vector3.Max(max, mesh.Vertices[mesh.Indices[t * 3 + k]]);
            }
        }
        return (min, max);
    }

    [Fact]
    public void Move_MovesSharedCornersAndKeepsTheTreeAroundThePolygons()
    {
        // Triangle 0 raised 5 m: its corners 0, 1, 2 move, and with them triangles 1 and 2 (they share 1 and 2), not corner 3.
        var move = NodeRunner.Data.Collisions.CollisionMove.Of([0], Matrix4x4.CreateTranslation(0, 0, 5));
        var (data, _) = YbnReader.Edit(Build(), 0, new HashSet<int>(), new Dictionary<int, byte>(), [move]);
        var mesh = YbnReader.Read(data)!;

        var corners = Enumerable.Range(0, 9).Select(i => mesh.Vertices[mesh.Indices[i]]).Distinct().ToList();
        Assert.Contains(corners, c => Vector3.Distance(c, new Vector3(100, 0, 5)) < 0.01f);
        Assert.Contains(corners, c => Vector3.Distance(c, new Vector3(101, 1, 0)) < 0.01f);
        Assert.Equal(3, corners.Count(c => MathF.Abs(c.Z - 5) < 0.01f));

        // Same corners as the change shown on the mesh read before.
        var expected = new NodeRunner.Data.Collisions.CollisionFileEdit { Moves = [move] }.Apply(YbnReader.Read(Build())!);
        for (int i = 0; i < 9; i++)
            Assert.True(Vector3.Distance(expected.Vertices[expected.Indices[i]], mesh.Vertices[mesh.Indices[i]]) < 0.01f);

        // The tree (geometry space) still holds every corner, and the composite's box holds the moved geometry.
        var center = ReadVector(data, Tree + 0x40);
        var quantum = ReadVector(data, Tree + 0x60);
        var min = center + new Vector3(S16(data, TreeNodes), S16(data, TreeNodes + 2), S16(data, TreeNodes + 4)) * quantum;
        var max = center + new Vector3(S16(data, TreeNodes + 6), S16(data, TreeNodes + 8), S16(data, TreeNodes + 10)) * quantum;
        foreach (var corner in corners.Select(c => c - new Vector3(100, 0, 0)))
        {
            Assert.True(corner.X >= min.X - 0.01f && corner.Y >= min.Y - 0.01f && corner.Z >= min.Z - 0.01f, $"{corner} < {min}");
            Assert.True(corner.X <= max.X + 0.01f && corner.Y <= max.Y + 0.01f && corner.Z <= max.Z + 0.01f, $"{corner} > {max}");
        }
        Assert.True(ReadVector(data, ChildBoxes + 16).Z >= 4.99f);
        Assert.True(ReadVector(data, Composite + 0x20).Z >= 4.99f);
    }

    [Fact]
    public void Move_OfOneCorner_MovesThatPlaceOnly()
    {
        var move = NodeRunner.Data.Collisions.CollisionMove.OfCorner(0, 1, Matrix4x4.CreateTranslation(0, 0, 5));
        var (data, _) = YbnReader.Edit(Build(), 0, new HashSet<int>(), new Dictionary<int, byte>(), [move]);
        var mesh = YbnReader.Read(data)!;

        var corners = Enumerable.Range(0, 9).Select(i => mesh.Vertices[mesh.Indices[i]]).Distinct().ToList();
        Assert.Single(corners, c => MathF.Abs(c.Z - 5) < 0.01f);

        // Same corners as the change shown on the mesh read before.
        var expected = new NodeRunner.Data.Collisions.CollisionFileEdit { Moves = [move] }.Apply(YbnReader.Read(Build())!);
        for (int i = 0; i < 9; i++)
            Assert.True(Vector3.Distance(expected.Vertices[expected.Indices[i]], mesh.Vertices[mesh.Indices[i]]) < 0.01f);
        Assert.True(Vector3.Distance(expected.Vertices[expected.Indices[1]], mesh.Vertices[mesh.Indices[1]]) < 0.01f);
        Assert.True(MathF.Abs(mesh.Vertices[mesh.Indices[1]].Z - 5) < 0.01f);
    }

    private static short S16(byte[] data, int at) => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(at));

    private static Vector3 ReadVector(byte[] data, int at) => new(
        BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at)),
        BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at + 4)),
        BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at + 8)));

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));

    private static byte[] Build()
    {
        var d = new byte[0x2000];
        void P(int at, int target) => BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(at), 0x50000000UL + (ulong)target);
        void F(int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(at), v);
        void V3(int at, Vector3 v) { F(at, v.X); F(at + 4, v.Y); F(at + 8, v.Z); }
        void S16(int at, int v) => BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(at), (short)v);
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at), (ushort)v);

        d[Composite + 0x10] = 10;
        P(Composite + 0x70, ChildPointers);
        P(Composite + 0x78, Transforms);
        P(Composite + 0x80, Transforms);
        P(Composite + 0x88, ChildBoxes);
        P(Composite + 0x90, ChildFlags);
        P(Composite + 0x98, ChildFlags);
        U16(Composite + 0xA0, 2);
        U16(Composite + 0xA2, 2);
        P(ChildPointers, Geometry);
        P(ChildPointers + 8, Box);
        // Transforms: rows of 3 floats + 1 word; geometry moved 100 m along X, box in place.
        for (int i = 0; i < 2; i++)
        {
            int m = Transforms + i * 64;
            F(m, 1);
            F(m + 20, 1);
            F(m + 40, 1);
            F(m + 48, i == 0 ? 100 : 0);
        }
        V3(ChildBoxes, new Vector3(100, 0, 0));
        V3(ChildBoxes + 16, new Vector3(101, 1, 0));
        V3(ChildBoxes + 32, new Vector3(-1));
        V3(ChildBoxes + 48, new Vector3(1));

        // Geometry with tree: 4 vertices on a 1 m square (shorts x 0.01), 3 triangles.
        d[Geometry + 0x10] = 8;
        P(Geometry + 0x88, Polygons);
        V3(Geometry + 0x90, new Vector3(0.01f));
        P(Geometry + 0xB0, Vertices);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(Geometry + 0xD0), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(Geometry + 0xD4), 3);
        P(Geometry + 0xF0, Materials);
        P(Geometry + 0x118, PolygonMaterials);
        d[Geometry + 0x120] = 2;
        P(Geometry + 0x130, Tree);
        int[][] squares = [[0, 0], [100, 0], [0, 100], [100, 100]];
        for (int v = 0; v < 4; v++)
        {
            S16(Vertices + v * 6, squares[v][0]);
            S16(Vertices + v * 6 + 2, squares[v][1]);
        }
        int[][] triangles = [[0, 1, 2, 1, 0xFFFF, 0xFFFF], [1, 3, 2, 0, 2, 0xFFFF], [1, 2, 3, 1, 0xFFFF, 0xFFFF]];
        for (int t = 0; t < 3; t++)
        {
            for (int k = 0; k < 6; k++)
                U16(Polygons + t * 16 + 4 + k * 2, triangles[t][k]);
        }
        d[Materials] = 7;
        d[Materials + 8] = 9;
        d[PolygonMaterials + 1] = 1;

        // Its tree: one leaf with the 3 triangles, room for 3 nodes and 1 tree.
        P(Tree, TreeNodes);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(Tree + 0x08), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(Tree + 0x0C), 3);
        V3(Tree + 0x50, new Vector3(100));
        V3(Tree + 0x60, new Vector3(0.01f));
        P(Tree + 0x70, TreeTrees);
        U16(Tree + 0x78, 1);
        U16(Tree + 0x7A, 1);
        S16(TreeNodes + 6, 100);
        S16(TreeNodes + 8, 100);
        S16(TreeNodes + 14, 3);
        S16(TreeTrees + 14, 1);

        // Lone box.
        d[Box + 0x10] = 3;
        V3(Box + 0x20, new Vector3(1));
        V3(Box + 0x30, new Vector3(-1));
        d[Box + 0x4C] = 4;
        return d;
    }
}
