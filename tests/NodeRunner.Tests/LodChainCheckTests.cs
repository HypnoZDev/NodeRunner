using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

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
}
