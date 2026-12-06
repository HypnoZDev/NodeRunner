using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;
using Xunit;

namespace NodeRunner.Tests;

public sealed class NavMeshEditsTests
{
    private const string Tile = "navmesh[100][120].ynv";

    private static NavMeshFile File(params NavMeshFile.Polygon[] polygons) => new()
    {
        TypeTag = 0x40620808,
        ContentFlags = 9,
        NameHash = 0x85CB3561,
        AreaId = 12100,
        Size = new Vector3(150, 150, 20),
        Vertices = [new(0, 0, 0), new(100, 0, 0), new(0, 100, 0)],
        Indices = [0, 1, 2],
        Edges = [new(0, 0), new(0, 0), new(0, 0)],
        AdjacentAreas = [],
        Polygons = [.. polygons],
        SectorTree = new NavMeshFile.Sector { Min = Vector3.Zero, Max = new(150, 150, 20), Cell = default },
        Portals = [],
        PortalLinks = [],
    };

    private static NavMeshFile.Polygon Polygon(ushort flags0, uint flags1) => new(flags0, 3, 0, 12100, default, flags1, 0x10000, 0);

    [Fact]
    public void Options_are_set_applied_and_saved()
    {
        var edits = new NavMeshEdits();
        var first = new NavMeshPolygonRef(Tile, 1);
        edits.SetFlags(first, new NavMeshPolygonFlags(4, 0x400, 7));
        edits.SetFlags(new NavMeshPolygonRef("navmesh[1][1].ynv", 0), new NavMeshPolygonFlags(1, 2, 3));
        edits.SetFlags(new NavMeshPolygonRef("navmesh[1][1].ynv", 0), null);

        var back = NavMeshEdits.FromJson(edits.ToJson());
        var file = back.Apply(Tile, File(Polygon(0, 0), Polygon(0, 0x40)));

        Assert.Equal([Tile], back.Tiles);
        Assert.Equal(new NavMeshPolygonFlags(4, 0x400, 7), back.FlagsOf(first));
        Assert.Equal(new NavMeshPolygonFlags(0, 0, 0x10000), NavMeshPolygonFlags.Of(file.Polygons[0]));
        Assert.Equal(new NavMeshPolygonFlags(4, 0x400, 7), NavMeshPolygonFlags.Of(file.Polygons[1]));
        Assert.True(file.ToTile().Polygons[1].IsRoad);
    }

    [Fact]
    public void Options_have_their_own_bits()
    {
        var flags = new NavMeshPolygonFlags(0, 0, 0);
        foreach (var option in Enum.GetValues<NavMeshOption>())
        {
            var on = flags.With(option, true);
            Assert.True(on.Has(option));
            Assert.Single(Enum.GetValues<NavMeshOption>(), o => on.Has(o));
            Assert.Equal(flags, on.With(option, false));
        }
        Assert.True(new NavMeshPolygonFlags(0, 0x2000, 0).Has(NavMeshOption.ShallowWater));
        Assert.True(new NavMeshPolygonFlags(0x80, 0, 0).Has(NavMeshOption.Water));
    }

    [Fact]
    public void A_switched_option_is_undone_and_forgotten_when_back_to_the_tile_own()
    {
        var edits = new NavMeshEdits();
        var polygon = new NavMeshPolygonRef(Tile, 0);
        var own = new NavMeshPolygonFlags(0, 0x400, 0);

        var on = NavMeshFlagsEdit.Switch(edits, [(polygon, own, own)], NavMeshOption.Pavement, true, "trottoir");
        on.Redo();
        Assert.Equal(own.With(NavMeshOption.Pavement, true), edits.FlagsOf(polygon));

        var off = NavMeshFlagsEdit.Switch(edits, [(polygon, edits.FlagsOf(polygon)!.Value, own)], NavMeshOption.Pavement, false, "trottoir");
        off.Redo();
        Assert.True(edits.IsEmpty);

        off.Undo();
        Assert.Equal(own.With(NavMeshOption.Pavement, true), edits.FlagsOf(polygon));
        on.Undo();
        Assert.True(edits.IsEmpty);
    }

    [Fact]
    public void A_switched_option_is_shared_online()
    {
        var ours = new NavMeshEdits();
        var theirs = new NavMeshEdits();
        var library = new MapLibrary();
        var polygon = new NavMeshPolygonRef(Tile, 5);
        var edit = NavMeshFlagsEdit.Switch(ours, [(polygon, new NavMeshPolygonFlags(0, 0, 9), new NavMeshPolygonFlags(0, 0, 9))],
            NavMeshOption.Water, true, "eau");
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var received = codecs.Apply(codecs.Encode(edit, library), new EditContext { Library = library, NavMeshes = theirs });

        Assert.Equal(ours.FlagsOf(polygon), theirs.FlagsOf(polygon));
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }

    [Fact]
    public void A_tile_starts_from_the_project_own_file_and_gets_it_back_when_undone()
    {
        string project = Path.Combine(Path.GetTempPath(), "nr-navmesh-" + Guid.NewGuid().ToString("N"));
        string stream = Path.Combine(project, "stream");
        Directory.CreateDirectory(stream);
        try
        {
            string own = Path.Combine(stream, Tile);
            System.IO.File.WriteAllBytes(own, [1]);
            Assert.Equal(own, new NavMeshSource(stream, new HashSet<string>()).ProjectFileOf(Tile));
            // Written by NodeRunner from the game's tile: no own first version.
            Assert.Null(new NavMeshSource(stream, new HashSet<string> { Tile }).ProjectFileOf(Tile));
            Assert.Null(new NavMeshSource(stream, new HashSet<string>()).ProjectFileOf("navmesh[1][1].ynv"));

            string original = NavMeshSource.OriginalOf(stream, Tile);
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            System.IO.File.WriteAllBytes(original, [2]);
            Assert.Equal(original, new NavMeshSource(stream, new HashSet<string> { Tile }).ProjectFileOf(Tile));

            // All its changes undone: the first version goes back; a game's tile written before goes.
            string other = Path.Combine(stream, "navmesh[1][1].ynv");
            System.IO.File.WriteAllBytes(other, [3]);
            var batch = new FileBatch();
            NavMeshFileSaver.PlanRemovals([Tile, "navmesh[1][1].ynv"], new NavMeshEdits(), stream, batch);
            batch.Commit();
            Assert.Equal([2], System.IO.File.ReadAllBytes(own));
            Assert.False(System.IO.File.Exists(original));
            Assert.False(System.IO.File.Exists(other));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    private static NavMeshFile Square()
    {
        // Two squares of 10 m side by side, sharing a side; the tile box is 150 x 150 x 20 m from (300, 450, 10).
        var min = new Vector3(300, 450, 10);
        var size = new Vector3(150, 150, 20);
        Vector3[] corners = [new(310, 460, 15), new(320, 460, 15), new(320, 470, 15), new(310, 470, 15), new(330, 460, 15), new(330, 470, 15)];
        var vertices = corners.Select(c => NavMeshGeometry.Quantize(c, min, size)).ToList();
        ushort[] indices = [0, 1, 2, 3, 1, 4, 5, 2];
        var leftLeaf = new NavMeshFile.Sector
        {
            Min = min, Max = min + new Vector3(75, 150, 20), Cell = default,
            Data = new NavMeshFile.SectorData { FirstPoint = 0, PolygonIds = [0, 1], Points = [] },
        };
        var rightLeaf = new NavMeshFile.Sector
        {
            Min = min + new Vector3(75, 0, 0), Max = min + size, Cell = default,
            Data = new NavMeshFile.SectorData { FirstPoint = 0, PolygonIds = [], Points = [new(100, 100, 100, 0, 1)] },
        };
        return new NavMeshFile
        {
            TypeTag = 0x40620808,
            ContentFlags = 9,
            NameHash = 1,
            AreaId = 12100,
            Size = size,
            Vertices = vertices,
            Indices = [.. indices],
            Edges = indices.Select(_ => new NavMeshFile.Edge(0, 0)).ToList(),
            AdjacentAreas = [],
            Polygons = [new(0, 4, 0, 12100, default, 0, 0x00AB0000, 0), new(0, 4, 4, 12100, default, 0, 0, 0)],
            SectorTree = new NavMeshFile.Sector { Min = min, Max = min + size, Cell = default, Children = [leftLeaf, rightLeaf] },
            Portals = [],
            PortalLinks = [],
        };
    }

    [Fact]
    public void A_moved_vertex_takes_its_polygons_along()
    {
        var file = Square();
        var edits = new NavMeshEdits();
        var corner = new NavMeshVertexRef(Tile, 1);
        // The shared corner goes 60 m east: both squares now reach the right half of the tile.
        var edit = new NavMeshMoveEdit(edits, "move", [(corner, new Vector3(380, 460, 15))]);
        edit.Redo();

        var moved = NavMeshEdits.FromJson(edits.ToJson()).Apply(Tile, file);
        var tile = moved.ToTile();
        Assert.True(Vector3.Distance(new Vector3(380, 460, 15), tile.Vertices[1]) < 0.01f);
        Assert.True(Vector3.Distance(file.PositionOf(file.Vertices[0]), tile.Vertices[0]) < 0.001f);
        Assert.Equal(new NavMeshFile.Box(310 * 4, 380 * 4, 460 * 4, 470 * 4, 15 * 4, 15 * 4), moved.Polygons[0].Cell);
        Assert.Equal(0x00AB0000u, moved.Polygons[0].Flags2 & 0xFFFF0000u);
        Assert.Equal([0, 1], moved.SectorTree.Children[1].Data!.PolygonIds.Select(i => (int)i));
        Assert.Equal([0, 1], moved.SectorTree.Children[0].Data!.PolygonIds.Select(i => (int)i));
        // The tile read before is untouched.
        Assert.Empty(file.SectorTree.Children[1].Data!.PolygonIds);

        edit.Undo();
        Assert.True(edits.IsEmpty);
    }

    [Fact]
    public void A_vertex_lifted_above_the_tile_grows_its_box()
    {
        var file = Square();
        var moved = NavMeshGeometry.MoveVertices(file, new Dictionary<int, Vector3> { [2] = new(320, 470, 45) });
        Assert.Equal(35f, moved.Size.Z, 3);
        Assert.Equal(45f, moved.SectorTree.Max.Z, 3);
        var tile = moved.ToTile();
        Assert.True(Vector3.Distance(new Vector3(320, 470, 45), tile.Vertices[2]) < 0.01f);
        for (int i = 0; i < 6; i++)
        {
            if (i != 2)
                Assert.True(Vector3.Distance(file.PositionOf(file.Vertices[i]), tile.Vertices[i]) < 0.01f);
        }
        var point = moved.SectorTree.Children[1].Data!.Points[0];
        var before = file.SectorTree.Children[1].Data!.Points[0];
        Assert.Equal(file.Min.Z + before.Z / 65535f * file.Size.Z, moved.Min.Z + point.Z / 65535f * moved.Size.Z, 2);
    }

    [Fact]
    public void A_vertex_on_the_side_of_its_tile_only_slides_along_it()
    {
        var min = new Vector3(0, 0, 0);
        var max = new Vector3(150, 150, 50);
        Assert.Equal(new Vector3(150, 25, 3), NavMeshGeometry.Constrain(new Vector3(150, 20, 0), new Vector3(160, 25, 3), min, max));
        Assert.Equal(new Vector3(0, 150, 9), NavMeshGeometry.Constrain(new Vector3(0, 150, 0), new Vector3(4, 140, 9), min, max));
        Assert.Equal(new Vector3(150, 40, 0), NavMeshGeometry.Constrain(new Vector3(140, 20, 0), new Vector3(170, 40, 0), min, max));
    }

    [Fact]
    public void A_move_is_shared_online()
    {
        var ours = new NavMeshEdits();
        var theirs = new NavMeshEdits();
        var library = new MapLibrary();
        var vertex = new NavMeshVertexRef(Tile, 3);
        var edit = new NavMeshMoveEdit(ours, "move", [(vertex, new Vector3(1, 2, 3))]);
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var received = codecs.Apply(codecs.Encode(edit, library), new EditContext { Library = library, NavMeshes = theirs });

        Assert.Equal(new Vector3(1, 2, 3), theirs.PositionOf(vertex));
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }

    private const string TileA = "navmesh[99][120].ynv";   // Area 4033.
    private const string TileB = "navmesh[102][120].ynv";  // Area 4034, east of A.

    // Square() as tile A, its two squares joined; tile B links its polygon 0 to A's polygon 1.
    private static (NavMeshFile A, NavMeshFile B) Joined()
    {
        var a = Square();
        a.AdjacentAreas.AddRange([4033u, 16383u, 3933u, 4032u, 4034u, 4133u]);
        a.Edges[1] = Link(0, 1);
        a.Edges[7] = Link(0, 0);
        var b = Square();
        b.AdjacentAreas.AddRange([4034u, 16383u, 3934u, 4033u, 4035u, 4134u]);
        b.Edges[0] = Link(3, 1);
        return (Renamed(a, 4033), Renamed(b, 4034));
    }

    private static NavMeshFile.Edge Link(uint slot, uint polygon) => new(slot | polygon << 5, slot | polygon << 5);

    private static (uint Slot, uint Polygon) Target(NavMeshFile.Edge edge) => (edge.First & 0x1F, (edge.First >> 5) & 0x3FFF);

    private static NavMeshFile Renamed(NavMeshFile file, int area)
    {
        file.AreaId = area;
        return file;
    }

    [Fact]
    public void A_deleted_polygon_is_left_out_and_the_links_to_it_and_after_it_follow()
    {
        var (a, b) = Joined();
        var edits = new NavMeshEdits();
        var edit = new NavMeshShapeEdit(edits, "delete", new NavMeshShapeEdit.Change { Deleted = [(new NavMeshPolygonRef(TileA, 0), true, 2)] });
        edit.Redo();

        Assert.Contains(TileB, edits.Tiles);
        var (writtenA, numbers, _) = edits.ApplyWithNumbers(TileA, a);
        Assert.Single(writtenA.Polygons);
        Assert.Equal([1], numbers);
        Assert.Equal((1u, 0x3FFFu), Target(writtenA.Edges[3]));
        Assert.Equal([0], writtenA.SectorTree.Children[0].Data!.PolygonIds.Select(i => (int)i));
        // B's link to A's polygon 1, now the first one.
        Assert.Equal((3u, 0u), Target(edits.Apply(TileB, b).Edges[0]));

        edit.Undo();
        Assert.True(edits.IsEmpty);
        Assert.Equal((3u, 1u), Target(edits.Apply(TileB, b).Edges[0]));
    }

    [Fact]
    public void An_added_polygon_gets_its_vertices_place_and_links()
    {
        var (a, _) = Joined();
        var edits = new NavMeshEdits();
        // A square north of polygon 0, on its corners 3 and 2 and two new ones.
        var polygon = new NavMeshPolygonRef(TileA, edits.NextPolygon(TileA, 2));
        int v1 = edits.NextVertex(TileA, 6), v2 = v1 + 1;
        var change = new NavMeshShapeEdit.Change
        {
            Added = [(polygon, new NavMeshAddedPolygon([3, 2, v1, v2], new NavMeshPolygonFlags(4, 0, 0)), 2)],
            Vertices = [(new NavMeshVertexRef(TileA, v1), new Vector3(320, 480, 15)), (new NavMeshVertexRef(TileA, v2), new Vector3(310, 480, 15))],
            Links = [(new NavMeshEdgeRef(TileA, polygon.Polygon, 0), new NavMeshLinkTarget(TileA, 0)), (new NavMeshEdgeRef(TileA, 0, 2), new NavMeshLinkTarget(TileA, polygon.Polygon))],
        };
        new NavMeshShapeEdit(edits, "add", change).Redo();

        var back = NavMeshEdits.FromJson(edits.ToJson());
        var (written, numbers, vertices) = back.ApplyWithNumbers(TileA, a);
        Assert.Equal(3, written.Polygons.Count);
        Assert.Equal([0, 1, 2], numbers);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], vertices);
        var tile = written.ToTile();
        Assert.Equal([new(310, 470, 15), new(320, 470, 15), new(320, 480, 15), new(310, 480, 15)],
            tile.PolygonVertices(tile.Polygons[2]).Select(v => new Vector3(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z))));
        Assert.Equal((0u, 0u), Target(written.Edges[written.Polygons[2].FirstIndex]));
        Assert.Equal((0u, 2u), Target(written.Edges[2]));
        Assert.Equal((ushort)4, written.Polygons[2].Flags0);
        Assert.Contains((ushort)2, written.SectorTree.Children[0].Data!.PolygonIds);
        Assert.Equal(new NavMeshFile.Box(310 * 4, 320 * 4, 470 * 4, 480 * 4, 15 * 4, 15 * 4), written.Polygons[2].Cell);
        var reread = NodeRunner.Data.Native.NavMeshes.YnvReader.ReadFile(
            NodeRunner.Data.Native.Resources.ResourceFile.Read(NodeRunner.Data.Native.NavMeshes.YnvWriter.Write(written)).Content);
        Assert.Equal(3, reread.Polygons.Count);
    }

    [Fact]
    public void Adding_and_deleting_is_shared_online()
    {
        var ours = new NavMeshEdits();
        var theirs = new NavMeshEdits();
        var library = new MapLibrary();
        var change = new NavMeshShapeEdit.Change
        {
            Deleted = [(new NavMeshPolygonRef(TileA, 1), true, 2)],
            Added = [(new NavMeshPolygonRef(TileA, 2), new NavMeshAddedPolygon([0, 1, 6], new NavMeshPolygonFlags(1, 2, 3)), 2)],
            Vertices = [(new NavMeshVertexRef(TileA, 6), new Vector3(1, 2, 3))],
            Links = [(new NavMeshEdgeRef(TileA, 2, 1), NavMeshLinkTarget.Nothing)],
        };
        var edit = new NavMeshShapeEdit(ours, "shape", change);
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var received = codecs.Apply(codecs.Encode(edit, library), new EditContext { Library = library, NavMeshes = theirs });

        Assert.Equal(ours.ToJson(), theirs.ToJson());
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }

    [Fact]
    public void A_new_polygon_must_be_convex_with_three_corners()
    {
        Assert.NotNull(NodeRunner.App.AppState.NavPolygonProblem([new(0, 0, 0), new(1, 0, 0)]));
        Assert.NotNull(NodeRunner.App.AppState.NavPolygonProblem([new(0, 0, 0), new(4, 0, 0), new(1, 1, 0), new(0, 4, 0)]));
        Assert.Null(NodeRunner.App.AppState.NavPolygonProblem([new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0)]));
        Assert.Null(NodeRunner.App.AppState.NavPolygonProblem([new(0, 0, 0), new(0, 4, 0), new(4, 4, 0), new(4, 0, 0)]));
    }
}
