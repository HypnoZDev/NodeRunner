using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

public class MapMergeTests
{
    private static MapEntity Entity(uint type, float x, uint guid = 0) =>
        new() { ArchetypeHash = type, Position = new Vector3(x, 0, 0), Guid = guid };

    private static List<MapEntity> Game() => [Entity(1, 0), Entity(2, 10), Entity(2, 20), Entity(3, 30)];

    [Fact]
    public void TakesWhatOnlyTheOtherVersionChanged()
    {
        var ours = Game();
        var theirs = Game();
        theirs[1] = Entity(2, 15);   // Moved.
        theirs.RemoveAt(3);          // Deleted.
        theirs.Add(Entity(9, 99));   // Added.

        var plan = MapMerge.Plan(Game(), ours, theirs);

        Assert.Single(plan.Moves);
        Assert.Same(ours[1], plan.Moves[0].Entity);
        Assert.Equal(15f, plan.Moves[0].Placement.Position.X);
        Assert.Same(ours[3], Assert.Single(plan.Deletions));
        Assert.Equal(9u, Assert.Single(plan.Additions).ArchetypeHash);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void DifferentChangesOnBothSidesAreConflicts()
    {
        var ours = Game();
        ours[0].SetPlacement(new Vector3(5, 0, 0), Quaternion.Identity, Vector3.One);
        ours.RemoveAt(3); // Deleted in an earlier session (absent from the saved file).
        var theirs = Game();
        theirs[0] = Entity(1, 7);
        theirs[3] = Entity(3, 33);

        var plan = MapMerge.Plan(Game(), ours, theirs);

        Assert.True(plan.IsEmpty);
        Assert.Equal(2, plan.Conflicts.Count);
    }

    [Fact]
    public void SameChangeOnBothSidesIsAlreadyThere()
    {
        var ours = Game();
        ours[2].SetPlacement(new Vector3(25, 0, 0), Quaternion.Identity, Vector3.One);
        var theirs = Game();
        theirs[2] = Entity(2, 25);

        var plan = MapMerge.Plan(Game(), ours, theirs);

        Assert.True(plan.IsEmpty);
        Assert.Empty(plan.Conflicts);
        Assert.Equal(1, plan.AlreadyThere);
    }

    [Fact]
    public void AMissingCopyInTheMiddleIsDeletedWithoutMovingAnother()
    {
        List<MapEntity> game = [Entity(2, 0), Entity(2, 10), Entity(2, 20)];
        List<MapEntity> theirs = [Entity(2, 20), Entity(2, 0)]; // The middle one deleted, the others reordered.
        var ours = game.Select(e => Entity(2, e.Position.X)).ToList();

        var plan = MapMerge.Plan(game, ours, theirs);

        Assert.Empty(plan.Moves);
        Assert.Empty(plan.Conflicts);
        Assert.Same(ours[1], Assert.Single(plan.Deletions));
    }

    [Fact]
    public void MovedDifferentlyOnBothSidesIsAConflict_AndAnUnclearPairingToo()
    {
        List<MapEntity> game = [Entity(2, 0), Entity(2, 10), Entity(2, 20)];
        var plan = MapMerge.Plan(game, [Entity(2, 0), Entity(2, 11), Entity(2, 20)], [Entity(2, 0), Entity(2, 12), Entity(2, 20)]);
        Assert.Single(plan.Conflicts);
        Assert.True(plan.IsEmpty);

        // Two copies moved to about the same distance from both old places: no guess.
        plan = MapMerge.Plan(game, [.. game], [Entity(2, 0), Entity(2, 15), Entity(2, 15.5f)]);
        Assert.Equal(2, plan.Conflicts.Count);
        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void MatchesByGuidBeforeOrder()
    {
        List<MapEntity> game = [Entity(2, 10, guid: 100), Entity(2, 20, guid: 200)];
        List<MapEntity> other = [Entity(2, 20, guid: 200)]; // The first one deleted.

        Assert.Equal([-1, 0], MapMerge.Match(game, other));
    }

    [Fact]
    public void ConflictChoices_AreAppliedAndUndoneInOneStep()
    {
        var ours = Game();
        var library = MapLibrary.Create([], (new MapData { NameHash = 5, Entities = ours }, "x.ymap"));
        ours[0].SetPlacement(new Vector3(5, 0, 0), Quaternion.Identity, Vector3.One);   // Moved here, moved there.
        ours[1].SetPlacement(new Vector3(12, 0, 0), Quaternion.Identity, Vector3.One);  // Moved here, deleted there.
        library.SetDeleted([ours[3]], true);                                             // Deleted here, moved there.
        var theirs = Game();
        theirs[0] = Entity(1, 7);
        theirs.RemoveAt(1);
        theirs[2] = Entity(3, 33);

        var plan = MapMerge.Plan(Game(), ours, theirs);
        Assert.Equal(3, plan.Conflicts.Count);
        Assert.All(plan.Conflicts, c => Assert.True(c.CanChoose));
        MergeConflict Of(MapEntity entity) => plan.Conflicts.Single(c => c.Ours == entity);
        Of(ours[0]).Choice = MergeChoice.Theirs;
        Of(ours[1]).Choice = MergeChoice.Theirs;
        Of(ours[3]).Choice = MergeChoice.Game;

        var edit = MergeEdit.Apply(library, plan, null, [], "Reprendre");
        Assert.IsType<ResolvedMergeEdit>(edit);
        Assert.Equal(7f, ours[0].Position.X);
        Assert.True(ours[1].IsDeleted);
        Assert.False(ours[3].IsDeleted);
        Assert.Equal(30f, ours[3].Position.X);

        edit.Undo();
        Assert.Equal(5f, ours[0].Position.X);
        Assert.False(ours[1].IsDeleted);
        Assert.Equal(12f, ours[1].Position.X);
        Assert.True(ours[3].IsDeleted);
    }

    [Fact]
    public void ConflictsLeftAlone_KeepOurs()
    {
        var ours = Game();
        var library = MapLibrary.Create([], (new MapData { NameHash = 5, Entities = ours }, "x.ymap"));
        ours[0].SetPlacement(new Vector3(5, 0, 0), Quaternion.Identity, Vector3.One);
        var theirs = Game();
        theirs[0] = Entity(1, 7);

        var plan = MapMerge.Plan(Game(), ours, theirs);
        var edit = MergeEdit.Apply(library, plan, null, [], "Reprendre");
        Assert.IsNotType<ResolvedMergeEdit>(edit);
        Assert.Equal(5f, ours[0].Position.X);
    }
}
