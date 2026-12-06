using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// Links between detailed objects and the simplified object (LOD) standing for them from far away, chosen in the editor.
public static class LodLinks
{
    public enum Refusal
    {
        None,
        SameObject,
        InsideInterior,     // Objects of an interior's archetype (.ytyp): their links are not in a map file.
        OtherParentMap,     // The child's map already names another parent map.
        NotCoarser,         // The parent would not be simpler than a child.
    }

    // Why parent cannot stand for these children from far away, None when it can. The parent may be in the children's
    // map or in its parent map (named by it, or given to it when it names none).
    public static Refusal Check(IReadOnlyList<MapEntity> children, MapEntity parent)
    {
        if (parent.Interior is not null || parent.Map is null)
            return Refusal.InsideInterior;
        int coarseness = Math.Max(parent.LodLevel.Coarseness(), LinkedLevel(parent.LodLevel).Coarseness());
        foreach (var child in children)
        {
            if (child == parent)
                return Refusal.SameObject;
            if (child.Interior is not null || child.Map is null)
                return Refusal.InsideInterior;
            if (child.Map != parent.Map && child.Map.ParentHash != 0 && child.Map.ParentHash != parent.Map.NameHash)
                return Refusal.OtherParentMap;
            if (ChildLevel(child.LodLevel).Coarseness() >= coarseness)
                return Refusal.NotCoarser;
        }
        return Refusal.None;
    }

    // A detailed object without LOD becomes a detailed object once linked.
    public static LodLevel ChildLevel(LodLevel level) => level == LodLevel.OrphanHd ? LodLevel.Hd : level;

    // A detailed object chosen as a parent becomes a LOD.
    public static LodLevel LinkedLevel(LodLevel level) => level is LodLevel.Hd or LodLevel.OrphanHd ? LodLevel.Lod : level;
}

// Objects given a lower-detail parent. Detailed objects without LOD become detailed objects with one, a detailed parent
// becomes a LOD whose children take over closer than they are drawn, and the children's map names the parent's map as
// its parent map when it named none.
public sealed class LodParentEdit : IEdit
{
    private readonly MapEntity[] _children;
    private readonly (MapEntity? Chosen, bool Cut, LodState Lod)[] _before;
    private readonly LodState _parentBefore, _parentAfter;
    private readonly LodState[] _childrenAfter;
    private readonly (MapData Map, uint Before)[] _parentMaps;

    private LodParentEdit(MapEntity[] children, MapEntity parent, string description)
    {
        _children = children;
        Parent = parent;
        Description = description;
        _before = [.. children.Select(c => (c.ChosenLodParent, c.IsLodLinkCut, LodState.Of(c)))];
        _childrenAfter = [.. children.Select(c => LodState.Of(c) with { Level = LodLinks.ChildLevel(c.LodLevel) })];
        _parentBefore = LodState.Of(parent);
        // Children take over within the farthest of their distances; the parent is drawn well beyond.
        float childDistance = parent.ChildLodDistance > 0f ? parent.ChildLodDistance : children.Max(c => c.LodDistance);
        float distance = parent.LodDistance > childDistance ? parent.LodDistance : LodModel.LodDistance(childDistance);
        _parentAfter = new LodState(LodLinks.LinkedLevel(parent.LodLevel), distance, childDistance,
            _parentBefore.Changed || parent.LodLevel != LodLinks.LinkedLevel(parent.LodLevel) || parent.ChildLodDistance <= 0f || parent.LodDistance <= childDistance);
        _parentMaps = [.. children.Select(c => c.Map!).Distinct()
            .Where(m => m != parent.Map && m.ParentHash == 0).Select(m => (m, m.ParentHash))];
    }

    public string Description { get; }
    public MapEntity Parent { get; }
    public MapEntity? Subject => _children[^1];
    public IEnumerable<MapEntity> Entities => [.. _children, Parent];
    public IReadOnlyList<MapEntity> Selection => _children;

    public static LodParentEdit Apply(IReadOnlyList<MapEntity> children, MapEntity parent, string description)
    {
        if (children.Count == 0)
            throw new ArgumentException("No object.", nameof(children));
        if (LodLinks.Check(children, parent) is not LodLinks.Refusal.None and var refusal)
            throw new InvalidOperationException($"LOD link refused: {refusal}.");
        var edit = new LodParentEdit([.. children], parent, description);
        edit.Redo();
        return edit;
    }

    public void Undo()
    {
        foreach (var (map, before) in _parentMaps)
            map.ParentHash = before;
        _parentBefore.Restore(Parent);
        for (int i = 0; i < _children.Length; i++)
        {
            var (chosen, cut, lod) = _before[i];
            _children[i].ChooseLodParent(chosen);
            _children[i].SetLodLinkCut(cut);
            lod.Restore(_children[i]);
        }
    }

    public void Redo()
    {
        foreach (var (map, _) in _parentMaps)
            map.ParentHash = Parent.Map!.NameHash;
        _parentAfter.Restore(Parent);
        for (int i = 0; i < _children.Length; i++)
        {
            var child = _children[i];
            // The file's link is dropped: the parent losing this child counts one child less.
            if (child.Parent is not null)
                child.SetLodLinkCut(true);
            child.ChooseLodParent(Parent);
            if (_childrenAfter[i].Level != child.LodLevel)
                (_childrenAfter[i] with { Changed = true }).Restore(child);
        }
    }
}

// Level of detail and distances of objects, changed together.
public sealed class LodValuesEdit : IEdit
{
    private readonly MapEntity[] _entities;
    private readonly LodState[] _before;

    private LodValuesEdit(MapEntity[] entities, LodLevel level, float lodDistance, float childLodDistance, string description)
    {
        _entities = entities;
        _before = [.. entities.Select(LodState.Of)];
        Level = level;
        LodDistance = lodDistance;
        ChildLodDistance = childLodDistance;
        Description = description;
    }

    public string Description { get; }
    public LodLevel Level { get; }
    public float LodDistance { get; }
    public float ChildLodDistance { get; }
    public MapEntity? Subject => _entities[^1];
    public IEnumerable<MapEntity> Entities => _entities;
    public IReadOnlyList<MapEntity> Selection => _entities;

    public static LodValuesEdit Apply(IReadOnlyList<MapEntity> entities, LodLevel level, float lodDistance, float childLodDistance, string description)
    {
        if (entities.Count == 0)
            throw new ArgumentException("No object.", nameof(entities));
        var edit = new LodValuesEdit([.. entities], level, lodDistance, childLodDistance, description);
        edit.Redo();
        return edit;
    }

    public void Undo()
    {
        for (int i = 0; i < _entities.Length; i++)
            _before[i].Restore(_entities[i]);
    }

    public void Redo()
    {
        foreach (var entity in _entities)
            entity.SetLod(Level, LodDistance, ChildLodDistance);
    }
}

internal readonly record struct LodState(LodLevel Level, float LodDistance, float ChildLodDistance, bool Changed)
{
    public static LodState Of(MapEntity e) => new(e.LodLevel, e.LodDistance, e.ChildLodDistance, e.IsLodChanged);

    public void Restore(MapEntity e) => e.SetLod(Level, LodDistance, ChildLodDistance, Changed);
}
