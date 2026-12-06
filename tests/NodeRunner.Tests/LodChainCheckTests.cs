using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class LodChainCheckTests
{
    private static MapEntity Entity(LodLevel level, int parent = -1, bool inParentMap = false) => new()
    {
        ArchetypeHash = 1,
        Position = Vector3.Zero,
        LodLevel = level,
        ParentIndex = parent,
        Flags = inParentMap ? 8u : 0u,
    };

    [Fact]
    public void SoundChain_HasNoIssue()
    {
        var parentMap = new MapData { NameHash = 10, Entities = [Entity(LodLevel.Lod)] };
        var map = new MapData { NameHash = 11, ParentHash = 10, Entities = [Entity(LodLevel.Hd, 0, inParentMap: true), Entity(LodLevel.OrphanHd)] };
        Assert.Empty(LodChainCheck.Check(map, parentMap));
        Assert.Empty(LodChainCheck.Check(parentMap, null));
    }

    [Fact]
    public void BrokenLinks_AreFound()
    {
        var parentMap = new MapData { NameHash = 10, Entities = [Entity(LodLevel.Lod), Entity(LodLevel.Hd)] };
        var map = new MapData
        {
            NameHash = 11,
            ParentHash = 10,
            Entities =
            [
                Entity(LodLevel.Hd, 5, inParentMap: true),      // No object 5 in the parent map.
                Entity(LodLevel.Hd, 1, inParentMap: true),      // Its "parent" is HD too.
                Entity(LodLevel.OrphanHd, 0, inParentMap: true),
            ],
        };
        var kinds = LodChainCheck.Check(map, parentMap).Select(i => i.Kind).ToList();
        Assert.Equal([LodChainCheck.Kind.ParentMissing, LodChainCheck.Kind.ParentNotCoarser, LodChainCheck.Kind.OrphanWithParent], kinds);

        // The parent map is named but not loaded: from far away nothing stands for the object.
        Assert.Equal(LodChainCheck.Kind.ParentMapMissing, Assert.Single(LodChainCheck.Check(
            new MapData { NameHash = 12, ParentHash = 99, Entities = [Entity(LodLevel.Hd, 0, inParentMap: true)] }, null)).Kind);
        // No parent map named at all (an object copied out of a game map): the game ignores the link.
        var copied = Assert.Single(LodChainCheck.Check(new MapData { NameHash = 13, Entities = [Entity(LodLevel.Hd, 172, inParentMap: true)] }, null));
        Assert.Equal(LodChainCheck.Kind.NoParentMap, copied.Kind);
        Assert.False(LodChainCheck.IsError(copied.Kind));
    }

    [Fact]
    public void DeletedParent_IsReported()
    {
        var lod = Entity(LodLevel.Lod);
        var map = new MapData { NameHash = 11, Entities = [lod, Entity(LodLevel.Hd, 0)] };
        lod.IsDeleted = true;
        var issue = Assert.Single(LodChainCheck.Check(map, null));
        Assert.Equal(LodChainCheck.Kind.ParentDeleted, issue.Kind);
        Assert.Same(lod, issue.Parent);
    }

    [Fact]
    public void CutLinks_AreWrittenAsNone_UndoneAndSharedOnline()
    {
        var file = DeletionTests.BuildYmap(0x1000, 0,
            new DeletionTests.Item(0x30, -1, LodLevel.Lod, ChildCount: 2),
            new DeletionTests.Item(0x31, 0, LodLevel.Hd),
            new DeletionTests.Item(0x32, 0, LodLevel.OrphanHd),
            new DeletionTests.Item(0x33, 9, LodLevel.Hd));
        var map = new YmapReader().Read(file);
        var library = MapLibrary.Create((map, "test.ymap"));
        var issues = LodChainCheck.Check(map, null);
        Assert.Equal([LodChainCheck.Kind.OrphanWithParent, LodChainCheck.Kind.ParentMissing], issues.Select(i => i.Kind));
        Assert.All(issues, i => Assert.True(LodChainCheck.CanCut(i.Kind)));

        var edit = LodLinkCutEdit.Apply(issues.Select(i => i.Entity).ToList(), "test");
        Assert.Empty(LodChainCheck.Check(map, null));
        var written = new YmapReader().Read(new YmapWriter().Write(file, map, MapExtents.Of(map)).Content);
        Assert.Equal(1, written.Entities[0].ChildCount);       // Only the HD child is left.
        Assert.Equal(0, written.Entities[1].ParentIndex);
        Assert.Equal(-1, written.Entities[2].ParentIndex);
        Assert.Equal(-1, written.Entities[3].ParentIndex);
        Assert.Equal(LodLevel.OrphanHd, written.Entities[3].LodLevel);
        Assert.Empty(LodChainCheck.Check(written, null));

        var codecs = EditCodecs.ForEditor();
        var message = codecs.Encode(edit, library);
        edit.Undo();
        Assert.Equal(2, LodChainCheck.Check(map, null).Count);
        Assert.IsType<LodLinkCutEdit>(codecs.Apply(message, new EditContext { Library = library }));
        Assert.Empty(LodChainCheck.Check(map, null));
    }
}
