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
}
