using NodeRunner.Data.Maps;
using NodeRunner.Data.NavMeshes;

namespace NodeRunner.Editor;

// Options given to navmesh polygons (pavement, road, water...), undone as one step.
public sealed class NavMeshFlagsEdit : IEdit
{
    private readonly NavMeshEdits _edits;
    private readonly List<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags? Flags)> _before = [];

    private NavMeshFlagsEdit(NavMeshEdits edits, string description, IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags? Flags)> after)
    {
        _edits = edits;
        Description = description;
        After = after;
        foreach (var (p, _) in after)
            _before.Add((p, edits.FlagsOf(p)));
    }

    public string Description { get; }
    public MapEntity? Subject => null;
    public IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags? Flags)> After { get; }
    public IEnumerable<NavMeshPolygonRef> Polygons => After.Select(a => a.Polygon);

    // One option switched on (or off) on polygons whose present options are given (as shown, and the tile's own); back
    // to null when they are the tile's own again.
    public static NavMeshFlagsEdit Switch(NavMeshEdits edits,
        IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags Shown, NavMeshPolygonFlags Own)> polygons, NavMeshOption option, bool on, string name)
    {
        var after = polygons.Select(p =>
        {
            var value = p.Shown.With(option, on);
            return (p.Polygon, value == p.Own ? (NavMeshPolygonFlags?)null : value);
        }).ToList();
        return new NavMeshFlagsEdit(edits, on ? L($"navmesh : {name} activé") : L($"navmesh : {name} désactivé"), after);
    }

    // The same change made elsewhere (another computer): polygons brought to these options.
    public static NavMeshFlagsEdit ToStates(NavMeshEdits edits, string description, IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags? Flags)> after)
    {
        var edit = new NavMeshFlagsEdit(edits, description, after);
        edit.Redo();
        return edit;
    }

    public void Redo()
    {
        foreach (var (p, flags) in After)
            _edits.SetFlags(p, flags);
    }

    public void Undo()
    {
        foreach (var (p, flags) in _before)
            _edits.SetFlags(p, flags);
    }
}

// Navmesh vertices moved (with the same vertices of the tiles next to them), undone as one step.
public sealed class NavMeshMoveEdit : IEdit
{
    private readonly NavMeshEdits _edits;
    private readonly List<(NavMeshVertexRef Vertex, System.Numerics.Vector3? Position)> _before = [];

    public NavMeshMoveEdit(NavMeshEdits edits, string description,
        IReadOnlyList<(NavMeshVertexRef Vertex, System.Numerics.Vector3? Position)> after)
    {
        _edits = edits;
        Description = description;
        After = after;
        foreach (var (v, _) in after)
            _before.Add((v, edits.PositionOf(v)));
    }

    public string Description { get; }
    public MapEntity? Subject => null;
    public IReadOnlyList<(NavMeshVertexRef Vertex, System.Numerics.Vector3? Position)> After { get; }

    public void Redo()
    {
        foreach (var (v, position) in After)
            _edits.SetPosition(v, position);
    }

    public void Undo()
    {
        foreach (var (v, position) in _before)
            _edits.SetPosition(v, position);
    }
}

// Navmesh polygons added or deleted, with their new vertices and what lies across their sides (and across the sides
// of the polygons next to them), undone as one step.
public sealed class NavMeshShapeEdit : IEdit
{
    public sealed record Change
    {
        public IReadOnlyList<(NavMeshPolygonRef Polygon, bool Deleted, int BasePolygons)> Deleted { get; init; } = [];
        public IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshAddedPolygon? Added, int BasePolygons)> Added { get; init; } = [];
        public IReadOnlyList<(NavMeshVertexRef Vertex, System.Numerics.Vector3? Position)> Vertices { get; init; } = [];
        public IReadOnlyList<(NavMeshEdgeRef Edge, NavMeshLinkTarget? Target)> Links { get; init; } = [];
    }

    private readonly NavMeshEdits _edits;

    public NavMeshShapeEdit(NavMeshEdits edits, string description, Change after)
    {
        _edits = edits;
        Description = description;
        After = after;
        Before = new Change
        {
            Deleted = after.Deleted.Select(d => (d.Polygon, edits.IsDeleted(d.Polygon), d.BasePolygons)).ToList(),
            Added = after.Added.Select(a => (a.Polygon, edits.AddedOf(a.Polygon), a.BasePolygons)).ToList(),
            Vertices = after.Vertices.Select(v => (v.Vertex, edits.PositionOf(v.Vertex))).ToList(),
            Links = after.Links.Select(l => (l.Edge, edits.LinkOf(l.Edge))).ToList(),
        };
    }

    public string Description { get; }
    public MapEntity? Subject => null;
    public Change After { get; }
    public Change Before { get; }

    public void Redo() => Set(After);

    public void Undo() => Set(Before);

    private void Set(Change change)
    {
        foreach (var (v, at) in change.Vertices)
            _edits.SetPosition(v, at);
        foreach (var (p, added, count) in change.Added)
            _edits.SetAdded(p, added, count);
        foreach (var (p, deleted, count) in change.Deleted)
            _edits.SetDeleted(p, deleted, count);
        foreach (var (e, target) in change.Links)
            _edits.SetLink(e, target);
    }
}
