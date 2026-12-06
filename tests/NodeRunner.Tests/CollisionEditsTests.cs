using System.Numerics;
using NodeRunner.Data.Collisions;
using Xunit;

namespace NodeRunner.Tests;

public sealed class CollisionEditsTests
{
    // Three triangles: polygons 0 and 1, then a lone primitive (-1).
    private static CollisionMesh Mesh() => new()
    {
        BoundsMin = Vector3.Zero,
        BoundsMax = Vector3.One,
        Vertices = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.One],
        Indices = [0, 1, 2, 1, 2, 3, 0, 2, 3],
        Materials = [1, 1, 5],
        Polygons = [0, 1, -1],
    };

    [Fact]
    public void Apply_RemovesPolygonsAndChangesMaterials()
    {
        var edit = new CollisionFileEdit();
        edit.Removed.Add(0);
        edit.Materials[1] = 9;

        var mesh = edit.Apply(Mesh());

        Assert.Equal(2, mesh.TriangleCount);
        Assert.Equal([1, -1], mesh.Polygons);
        Assert.Equal([9, 5], mesh.Materials);
        Assert.Equal([1, 2, 3, 0, 2, 3], mesh.Indices);
    }

    [Fact]
    public void Edits_RoundTripThroughJsonAndForgetEmptyFiles()
    {
        var edits = new CollisionEdits();
        edits.SetRemoved("a.ybn", [3, 4], removed: true);
        edits.SetMaterial("a.ybn", 7, 12);
        edits.SetMaterial("b.ybn", 1, 2);
        edits.SetMaterial("b.ybn", 1, null);
        int revision = edits.Revision;

        var back = CollisionEdits.FromJson(edits.ToJson());

        Assert.Equal(4, revision);
        Assert.Null(back.For("b.ybn"));
        Assert.True(back.IsRemoved("A.YBN", 4));
        Assert.Equal((byte)12, back.MaterialOf("a.ybn", 7));
    }

    [Fact]
    public void Flags_are_applied_and_saved()
    {
        var edits = new CollisionEdits();
        edits.SetFlags("a.ybn", 1, CollisionFlags.Stairs);
        edits.SetFlags("b.ybn", 0, CollisionFlags.NoDecal);
        edits.SetFlags("b.ybn", 0, null);

        var back = CollisionEdits.FromJson(edits.ToJson());
        var mesh = back.Apply("a.ybn", Mesh());

        Assert.Null(back.For("b.ybn"));
        Assert.Equal(CollisionFlags.Stairs, back.FlagsOf("a.ybn", 1));
        Assert.Equal([0, CollisionFlags.Stairs, 0], mesh.Flags);
    }

    [Fact]
    public void Added_triangles_are_numbered_saved_and_edited_like_the_others()
    {
        var edits = new CollisionEdits();
        edits.AddTriangles("a.ybn", [CollisionTriangle.Of(new(0, 0, 5), new(1, 0, 5), new(0, 1, 5), 4, 0),
            CollisionTriangle.Of(new(0, 0, 6), new(1, 0, 6), new(0, 1, 6), 4, 0)]);
        int first = CollisionFileEdit.AddedBase, second = CollisionFileEdit.AddedBase + 1;
        edits.SetMaterial("a.ybn", first, 20);
        edits.SetFlags("a.ybn", first, CollisionFlags.NotClimbable);
        edits.AddMove("a.ybn", CollisionMove.Of([first], Matrix4x4.CreateTranslation(0, 0, 1)));

        var back = CollisionEdits.FromJson(edits.ToJson());
        var mesh = back.Apply("a.ybn", Mesh());

        Assert.Equal(5, mesh.TriangleCount);
        Assert.Equal([0, 1, -1, first, second], mesh.Polygons);
        Assert.Equal((byte)20, mesh.Materials[3]);
        Assert.Equal(CollisionFlags.NotClimbable, mesh.Flags[3]);
        Assert.Equal(6f, mesh.Vertices[mesh.Indices[9]].Z);
        Assert.Equal(6f, mesh.BoundsMax.Z);

        back.SetRemoved("a.ybn", [first], removed: true);
        Assert.Equal([second], back.Apply("a.ybn", Mesh()).Polygons.Skip(3));
        back.RemoveLastTriangles("a.ybn", 2);
        back.SetRemoved("a.ybn", [first], removed: false);
        Assert.Equal(3, back.Apply("a.ybn", Mesh()).TriangleCount);
    }

    [Fact]
    public void Moves_are_saved_and_move_the_shared_corners()
    {
        var edits = new CollisionEdits();
        var move = CollisionMove.Of([0], Matrix4x4.CreateTranslation(0, 0, 2));
        edits.AddMove("a.ybn", move);

        var back = CollisionEdits.FromJson(edits.ToJson());
        var mesh = back.Apply("a.ybn", Mesh());

        Assert.Equal(move.Transform, back.For("a.ybn")!.Moves.Single().Transform);
        // Polygon 0's corners go up, and with them the same corners of the other triangles.
        foreach (int i in mesh.Indices.Take(3))
            Assert.Equal(Mesh().Vertices[i].Z + 2, mesh.Vertices[i].Z);
        Assert.Equal(mesh.BoundsMax.Z, mesh.Vertices.Max(v => v.Z));

        edits.RemoveMove("a.ybn", move);
        Assert.Null(edits.For("a.ybn"));
    }

    [Fact]
    public void A_corner_moved_alone_takes_only_that_place_along()
    {
        var edits = new CollisionEdits();
        // Corner 1 of polygon 1 = vertex 2 (0, 1, 0), shared with polygon 0 and the lone primitive.
        edits.AddMove("a.ybn", CollisionMove.OfCorner(1, 1, Matrix4x4.CreateTranslation(0, 0, 3)));

        var back = CollisionEdits.FromJson(edits.ToJson());
        var mesh = back.Apply("a.ybn", Mesh());

        Assert.Equal(1, back.For("a.ybn")!.Moves.Single().Corner);
        Assert.Equal(new Vector3(0, 1, 3), mesh.Vertices[2]);
        Assert.Equal([Vector3.Zero, Vector3.UnitX, Vector3.One], new[] { mesh.Vertices[0], mesh.Vertices[1], mesh.Vertices[3] });
    }

    [Fact]
    public void Added_shapes_are_saved_moved_and_shown_whole()
    {
        var edits = new CollisionEdits();
        edits.AddTriangles("a.ybn", [CollisionTriangle.Sphere(new(0, 0, 10), 1f, 4, 0),
            CollisionTriangle.Box(new(5, 0, 1), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 6, 0)]);
        int sphere = CollisionFileEdit.AddedBase;
        edits.AddMove("a.ybn", CollisionMove.Of([sphere], Matrix4x4.CreateTranslation(0, 0, 2)));

        var back = CollisionEdits.FromJson(edits.ToJson());
        var mesh = back.Apply("a.ybn", Mesh());

        var added = back.For("a.ybn")!.AddedNow().ToList();
        Assert.Equal(CollisionShape.Sphere, added[0].Shape);
        Assert.Equal(new Vector3(0, 0, 12), added[0].A);
        Assert.Equal(1f, added[0].Radius);
        Assert.Equal(13f, mesh.BoundsMax.Z, 2);
        // The box: 12 triangles numbered like it, from (4, -1, 0) to (6, 1, 2).
        var box = Enumerable.Range(0, mesh.TriangleCount).Where(t => mesh.Polygons[t] == sphere + 1).ToList();
        Assert.Equal(12, box.Count);
        var corners = box.SelectMany(t => Enumerable.Range(0, 3).Select(k => mesh.Vertices[mesh.Indices[t * 3 + k]])).ToList();
        Assert.Equal(new Vector3(4, -1, 0), corners.Aggregate(Vector3.Min));
        Assert.Equal(new Vector3(6, 1, 2), corners.Aggregate(Vector3.Max));
    }

    [Fact]
    public void A_created_file_is_saved_and_gone_when_its_first_shapes_are_undone()
    {
        var edits = new CollisionEdits();
        edits.AddTriangles("new.ybn", [CollisionTriangle.Sphere(new(0, 0, 1), 1f, 4, 0)], create: true);
        edits.AddTriangles("new.ybn", [CollisionTriangle.Sphere(new(3, 0, 1), 1f, 4, 0)]);

        var back = CollisionEdits.FromJson(edits.ToJson());
        Assert.True(back.IsCreated("new.ybn"));
        Assert.Equal(["new.ybn"], back.CreatedFiles);

        edits.RemoveLastTriangles("new.ybn", 1);
        Assert.True(edits.IsCreated("new.ybn"));
        edits.RemoveLastTriangles("new.ybn", 1, uncreate: true);
        Assert.False(edits.IsCreated("new.ybn"));
        Assert.Null(edits.For("new.ybn"));
    }

    [Fact]
    public void A_corner_of_an_added_triangle_moves_the_added_corners_at_the_same_place()
    {
        var edits = new CollisionEdits();
        edits.AddTriangles("a.ybn", [CollisionTriangle.Of(new(0, 0, 5), new(1, 0, 5), new(0, 1, 5), 4, 0),
            CollisionTriangle.Of(new(1, 0, 5), new(1, 1, 5), new(0, 1, 5), 4, 0)]);
        edits.AddMove("a.ybn", CollisionMove.OfCorner(CollisionFileEdit.AddedBase, 1, Matrix4x4.CreateTranslation(0, 0, 1)));

        var added = edits.For("a.ybn")!.AddedNow().ToList();

        Assert.Equal(new Vector3(1, 0, 6), added[0].B);
        Assert.Equal(new Vector3(1, 0, 6), added[1].A);
        Assert.Equal(new Vector3(0, 0, 5), added[0].A);
        Assert.Equal(new Vector3(0, 1, 5), added[1].C);
    }
}
