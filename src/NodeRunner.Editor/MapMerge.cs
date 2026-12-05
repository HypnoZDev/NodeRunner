using System.Numerics;
using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

public enum MergeConflictKind
{
    Undecidable,            // Several objects of one model changed near each other: cannot be paired for sure.
    MovedHereDeletedThere,
    DeletedHereMovedThere,
    MovedBoth,
}

public enum MergeChoice { Ours, Theirs, Game }

// An object both versions changed in different ways. Ours is kept unless another choice is made.
// Theirs is null when the other version deleted it.
public sealed class MergeConflict(uint archetypeHash, Vector3 position, string reason, MergeConflictKind kind = MergeConflictKind.Undecidable,
    MapEntity? ours = null, Placement? game = null, Placement? theirs = null)
{
    public uint ArchetypeHash { get; } = archetypeHash;
    public Vector3 Position { get; } = position;
    public string Reason { get; } = reason;
    public MergeConflictKind Kind { get; } = kind;
    public MapEntity? Ours { get; } = ours;
    public Placement? Game { get; } = game;
    public Placement? Theirs { get; } = theirs;
    public MergeChoice Choice { get; set; }

    public bool CanChoose => Kind != MergeConflictKind.Undecidable && Ours is { CanEdit: true } && Game is not null;
}

// What taking the changes of another version of a map file brings into ours.
public sealed class MergePlan
{
    public List<(MapEntity Entity, Placement Placement)> Moves { get; } = [];
    public List<MapEntity> Deletions { get; } = [];

    // Objects deleted on our side to bring back (with a move in Moves): only from conflict choices or Online.
    public List<MapEntity> Restorations { get; } = [];

    // Objects the other version added to the game's file: re-created as new objects.
    public List<(uint ArchetypeHash, Placement Placement)> Additions { get; } = [];

    public List<MergeConflict> Conflicts { get; } = [];

    // Changes of the other version ours already has.
    public int AlreadyThere { get; set; }

    public bool IsEmpty => Moves.Count == 0 && Deletions.Count == 0 && Additions.Count == 0;
}

// Three-way merge of a map file: the game's version (base), ours (in memory) and another one (a file of another
// project or resource made from the same game file). Each object is compared with the game's: a change made on one
// side only is taken, the same change on both sides is fine, different changes are a conflict.
public static class MapMerge
{
    public static MergePlan Plan(IReadOnlyList<MapEntity> gameEntities, IReadOnlyList<MapEntity> ours, IReadOnlyList<MapEntity> theirs)
    {
        var plan = new MergePlan();
        var ourResult = EntityMatch.Find(gameEntities, ours);
        var theirResult = EntityMatch.Find(gameEntities, theirs);
        var ourMatch = ourResult.Match;
        var theirMatch = theirResult.Match;

        for (int i = 0; i < gameEntities.Count; i++)
        {
            var original = gameEntities[i];
            if (ourResult.Ambiguous[i] || theirResult.Ambiguous[i])
            {
                // Several objects of this type changed near each other: which one is which cannot be told for sure.
                plan.Conflicts.Add(new(original.ArchetypeHash, original.Position, L("objets du même modèle impossibles à distinguer avec certitude")));
                continue;
            }
            var mine = ourMatch[i] >= 0 ? ours[ourMatch[i]] : null;
            var other = theirMatch[i] >= 0 ? theirs[theirMatch[i]] : null;
            var basePlacement = Placement.Of(original);
            bool theyDeleted = other is null;
            bool theyMoved = other is not null && !Same(basePlacement, Placement.Of(other));
            if (!theyDeleted && !theyMoved)
                continue;

            bool weDeleted = mine is null || mine.IsDeleted;
            bool weMoved = mine is { IsDeleted: false } && !Same(basePlacement, Placement.Of(mine));

            if (theyDeleted)
            {
                if (weDeleted)
                    plan.AlreadyThere++;
                else if (weMoved)
                    plan.Conflicts.Add(new(original.ArchetypeHash, original.Position, L("déplacé ici, supprimé dans l'autre version"),
                        MergeConflictKind.MovedHereDeletedThere, mine, basePlacement));
                else if (mine!.CanEdit)
                    plan.Deletions.Add(mine);
            }
            else
            {
                var theirPlacement = Placement.Of(other!);
                if (weDeleted)
                    plan.Conflicts.Add(new(original.ArchetypeHash, original.Position, L("supprimé ici, déplacé dans l'autre version"),
                        MergeConflictKind.DeletedHereMovedThere, mine, basePlacement, theirPlacement));
                else if (weMoved)
                {
                    if (Same(Placement.Of(mine!), theirPlacement))
                        plan.AlreadyThere++;
                    else
                        plan.Conflicts.Add(new(original.ArchetypeHash, original.Position, L("déplacé différemment dans les deux versions"),
                            MergeConflictKind.MovedBoth, mine, basePlacement, theirPlacement));
                }
                else if (mine!.CanEdit)
                    plan.Moves.Add((mine, theirPlacement));
            }
        }

        var matched = new HashSet<int>(theirMatch.Where(m => m >= 0));
        for (int j = 0; j < theirs.Count; j++)
        {
            if (!matched.Contains(j) && !theirResult.OtherAmbiguous[j])
                plan.Additions.Add((theirs[j].ArchetypeHash, Placement.Of(theirs[j])));
        }
        return plan;
    }

    // For each game entity, the index of the same object in other (-1 if gone or undecided): EntityMatch.
    public static int[] Match(IReadOnlyList<MapEntity> gameEntities, IReadOnlyList<MapEntity> other) =>
        EntityMatch.Find(gameEntities, other).Match;

    // Equal up to the precision lost when a file is written.
    public static bool Same(Placement a, Placement b) =>
        Vector3.DistanceSquared(a.Position, b.Position) < 1e-6f
        && Vector3.DistanceSquared(a.Scale, b.Scale) < 1e-8f
        && MathF.Abs(Quaternion.Dot(a.Orientation, b.Orientation)) > 0.99999f;
}

// The changes of another version taken in one undo step: objects moved, deleted, brought back and added.
public class MergeEdit : IEdit
{
    private readonly MapLibrary _library;
    private readonly List<(MapEntity Entity, Placement Before, Placement After)> _moves;
    private readonly MapEntity[] _deleted;
    private readonly MapEntity[] _restored;
    private readonly MapEntity[] _added;

    private protected MergeEdit(MapLibrary library, List<(MapEntity, Placement, Placement)> moves, MapEntity[] deleted, MapEntity[] restored,
        MapEntity[] added, string description)
    {
        _library = library;
        _moves = moves;
        _deleted = deleted;
        _restored = restored;
        _added = added;
        Description = description;
    }

    public string Description { get; }
    public MapEntity? Subject => null;
    public IEnumerable<MapEntity> Entities => _moves.Select(m => m.Entity).Concat(_deleted).Concat(_restored).Concat(_added).Distinct();
    public IReadOnlyList<MapEntity> Selection => [];

    public IReadOnlyList<(MapEntity Entity, Placement Before, Placement After)> Moves => _moves;
    public IReadOnlyList<MapEntity> Deleted => _deleted;
    public IReadOnlyList<MapEntity> Restored => _restored;
    public IReadOnlyList<MapEntity> Added => _added;

    // added: new objects already made for plan.Additions, put in addTo (the project's own map). The choices made on the
    // plan's conflicts are applied too.
    public static MergeEdit Apply(MapLibrary library, MergePlan plan, MapData? addTo, IReadOnlyList<MapEntity> added, string description)
    {
        var moves = plan.Moves.Select(m => (m.Entity, Placement.Of(m.Entity), m.Placement)).ToList();
        var deleted = new List<MapEntity>(plan.Deletions);
        var restored = new List<MapEntity>(plan.Restorations);
        foreach (var conflict in plan.Conflicts)
        {
            if (conflict.Choice == MergeChoice.Ours || !conflict.CanChoose)
                continue;
            var entity = conflict.Ours!;
            var target = conflict.Choice == MergeChoice.Game ? conflict.Game : conflict.Theirs;
            if (target is null)
            {
                deleted.Add(entity);
                continue;
            }
            if (entity.IsDeleted)
                restored.Add(entity);
            moves.Add((entity, Placement.Of(entity), target.Value));
        }
        if (addTo is not null)
        {
            foreach (var entity in added)
                library.AddEntity(addTo, entity);
        }
        MapEntity[] addedNow = addTo is null ? [] : [.. added];
        MergeEdit edit = restored.Count == 0
            ? new MergeEdit(library, moves, [.. deleted], [], addedNow, description)
            : new ResolvedMergeEdit(library, moves, [.. deleted], [.. restored], addedNow, description);
        edit.Redo();
        return edit;
    }

    public void Undo()
    {
        foreach (var (entity, before, _) in _moves)
            before.ApplyTo(entity);
        _library.SetDeleted(_deleted, false);
        _library.SetDeleted(_restored, true);
        _library.SetDeleted(_added, true);
    }

    public void Redo()
    {
        foreach (var (entity, _, after) in _moves)
            after.ApplyTo(entity);
        _library.SetDeleted(_deleted, true);
        _library.SetDeleted(_restored, false);
        _library.SetDeleted(_added, false);
    }
}

// A merge that brings back objects deleted on our side (its own Online codec, the "merge" one predating it).
public sealed class ResolvedMergeEdit : MergeEdit
{
    internal ResolvedMergeEdit(MapLibrary library, List<(MapEntity, Placement, Placement)> moves, MapEntity[] deleted, MapEntity[] restored,
        MapEntity[] added, string description) : base(library, moves, deleted, restored, added, description)
    {
    }
}
