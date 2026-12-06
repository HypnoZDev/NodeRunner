using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// Links between a detailed object and its simplified version (LOD) in a map file. None of these is found in the game's
// own maps: each one comes from an edit or another tool. Distances are not checked: the game's files differ between
// an object's distance and its parent's switch distance thousands of times and are drawn fine.
public static class LodChainCheck
{
    public enum Kind
    {
        ParentMapMissing,   // The parent is said to be in the parent map, which is not there.
        NoParentMap,        // The parent is said to be in the parent map, but the map names none: the link is ignored.
        ParentMissing,      // No object at the parent's number.
        ParentNotCoarser,   // The "parent" is not a simpler level: the game ignores the link.
        OrphanWithParent,   // Marked as having no LOD, yet linked to one.
        ParentDeleted,      // The parent is deleted: nothing stands for the object from far away.
    }

    public readonly record struct Issue(Kind Kind, MapEntity Entity, MapEntity? Parent);

    // The others are links the game ignores (copied objects keep their old parent's number...) or a LOD deleted on
    // purpose.
    public static bool IsError(Kind kind) => kind is Kind.ParentMapMissing or Kind.ParentMissing;

    // Links dropped by LodLinkCutEdit: those pointing nowhere or ignored by the game. A missing parent map is not one
    // (adding the map repairs it), nor a deleted parent (deleted on purpose, the object keeps its own distance).
    public static bool CanCut(Kind kind) =>
        kind is Kind.ParentMissing or Kind.NoParentMap or Kind.ParentNotCoarser or Kind.OrphanWithParent;

    public static List<Issue> Check(MapData map, MapData? parentMap)
    {
        var issues = new List<Issue>();
        var entities = map.Entities;
        for (int i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            if (entity.IsDeleted || entity.IsLodLinkCut || entity.ChosenLodParent is not null || entity.ParentIndex < 0)
                continue;
            if (entity.LodLevel == LodLevel.OrphanHd)
            {
                issues.Add(new Issue(Kind.OrphanWithParent, entity, null));
                continue;
            }
            if (entity.LodInParentMap && map.ParentHash == 0)
            {
                issues.Add(new Issue(Kind.NoParentMap, entity, null));
                continue;
            }
            var candidates = entity.LodInParentMap ? parentMap?.Entities : entities;
            if (candidates is null)
            {
                issues.Add(new Issue(Kind.ParentMapMissing, entity, null));
                continue;
            }
            int index = entity.ParentIndex;
            if (index >= candidates.Count || candidates == entities && index == i)
            {
                issues.Add(new Issue(Kind.ParentMissing, entity, null));
                continue;
            }
            var parent = candidates[index];
            if (parent.LodLevel.Coarseness() <= entity.LodLevel.Coarseness())
                issues.Add(new Issue(Kind.ParentNotCoarser, entity, parent));
            else if (parent.IsDeleted)
                issues.Add(new Issue(Kind.ParentDeleted, entity, parent));
        }
        return issues;
    }
}

// Links to a lower-detail parent dropped (LodChainCheck.CanCut): written as none.
public sealed class LodLinkCutEdit : IEdit
{
    private readonly MapEntity[] _entities;

    private LodLinkCutEdit(MapEntity[] entities, string description)
    {
        _entities = entities;
        _before = [.. entities.Select(e => (e.ChosenLodParent, e.IsLodLinkCut))];
        Description = description;
    }

    private readonly (MapEntity? Chosen, bool Cut)[] _before;

    public string Description { get; }
    public MapEntity? Subject => _entities[^1];
    // With the chosen parents losing a child: they count their children again.
    public IEnumerable<MapEntity> Entities => _entities.Concat(_before.Select(b => b.Chosen).OfType<MapEntity>());
    public IReadOnlyList<MapEntity> Selection => _entities;

    public static LodLinkCutEdit Apply(IReadOnlyList<MapEntity> entities, string description)
    {
        if (entities.Count == 0)
            throw new ArgumentException("No object.", nameof(entities));
        var edit = new LodLinkCutEdit([.. entities], description);
        edit.Redo();
        return edit;
    }

    public void Undo()
    {
        for (int i = 0; i < _entities.Length; i++)
        {
            _entities[i].SetLodLinkCut(_before[i].Cut);
            _entities[i].ChooseLodParent(_before[i].Chosen);
        }
    }

    public void Redo()
    {
        foreach (var entity in _entities)
        {
            entity.SetLodLinkCut(true);
            entity.ChooseLodParent(null);
        }
    }
}
