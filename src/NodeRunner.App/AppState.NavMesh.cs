using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    // Hand changes to the navmesh of the project.
    public NavMeshEdits NavMeshEdits { get; private set; } = new();

    // Where the tiles' first versions are read (changes after each project load and save).
    public NavMeshSource NavMeshSource { get; private set; } = NavMeshSource.Game;

    private readonly HashSet<NavMeshPolygonRef> _selectedNavPolygons = [];

    public IReadOnlySet<NavMeshPolygonRef> SelectedNavPolygons => _selectedNavPolygons;

    // Incremented when the navmesh selection changes (the 3D view rebuilds its highlight).
    public int NavSelectionVersion { get; private set; }

    public void SelectNavPolygons(IEnumerable<NavMeshPolygonRef> polygons, CollisionSelectMode mode)
    {
        if (mode == CollisionSelectMode.Replace)
            _selectedNavPolygons.Clear();
        foreach (var polygon in polygons)
        {
            if (mode == CollisionSelectMode.Toggle && !_selectedNavPolygons.Add(polygon))
                _selectedNavPolygons.Remove(polygon);
            else
                _selectedNavPolygons.Add(polygon);
        }
        NavSelectionVersion++;
    }

    // Switches an option of the selected polygons (shown: their present options, as the navmesh layer gives them).
    public void SetNavOption(IReadOnlyList<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags Shown, NavMeshPolygonFlags Own)> polygons,
        NavMeshOption option, bool on, string name)
    {
        if (polygons.Count == 0)
            return;
        Apply(NavMeshFlagsEdit.Switch(NavMeshEdits, polygons, option, on, name));
    }

    // Navmesh vertices brought to new places (world positions), as one undo step.
    public void MoveNavVertices(IReadOnlyList<(NavMeshVertexRef Vertex, System.Numerics.Vector3 Position)> moves, string description)
    {
        if (moves.Count == 0)
            return;
        Apply(new NavMeshMoveEdit(NavMeshEdits, description, moves.Select(m => (m.Vertex, (System.Numerics.Vector3?)m.Position)).ToList()));
    }

    // Navmesh changes not written to the project yet.
    public bool NavMeshPending => NavMeshEdits.Revision != _savedNavMeshRevision;

    private int _savedNavMeshRevision;

    // The project's navmesh changes (navmesh.json next to projet.json); none without a project.
    private void LoadNavMeshEdits()
    {
        NavMeshEdits = new NavMeshEdits();
        if (Project is { } project && Path.Combine(project.Folder, NavMeshEdits.FileName) is var file && File.Exists(file))
        {
            try
            {
                NavMeshEdits = NavMeshEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{NavMeshEdits.FileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedNavMeshRevision = NavMeshEdits.Revision;
        NavMeshSource = new NavMeshSource(SaveFolder, new HashSet<string>(NavMeshEdits.Tiles, StringComparer.OrdinalIgnoreCase));
        SelectNavPolygons([], CollisionSelectMode.Replace);
    }

    private void SaveNavMeshEdits(string stream, MapFileSaver.Report report)
    {
        // The .ynv files and navmesh.json change together or not at all.
        var batch = new FileBatch();
        if (PlanNavMeshEdits(stream, report, batch) is not { } names)
            return;
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{NavMeshEdits.FileName} : {ex.Message}");
            return;
        }
        report.Saved.AddRange(names);
        NavMeshSource = new NavMeshSource(stream, new HashSet<string>(NavMeshEdits.Tiles, StringComparer.OrdinalIgnoreCase));
    }

    // What SaveNavMeshEdits writes, added to batch: the .ynv names; null when a tile could not be built (reported).
    private List<string>? PlanNavMeshEdits(string stream, MapFileSaver.Report report, FileBatch batch)
    {
        if (Project is not { } project)
            return null;
        string file = Path.Combine(project.Folder, NavMeshEdits.FileName);
        try
        {
            if (File.Exists(file))
                NavMeshFileSaver.PlanRemovals(NavMeshEdits.FromJson(File.ReadAllText(file)).Tiles, NavMeshEdits, stream, batch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            report.Errors.Add($"{NavMeshEdits.FileName} : {ex.Message}");
            return null;
        }
        int errors = report.Errors.Count;
        var names = NavMeshFileSaver.Plan(World, NavMeshEdits, NavMeshSource, stream, report, batch, keepOriginals: true);
        if (report.Errors.Count > errors)
            return null;
        if (NavMeshEdits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, NavMeshEdits.ToJson());
        return names;
    }
}
