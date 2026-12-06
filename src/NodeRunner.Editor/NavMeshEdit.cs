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
