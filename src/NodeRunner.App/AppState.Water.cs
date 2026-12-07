using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Water;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    // Hand changes to the game's water files (water tool).
    public WaterEdits WaterEdits { get; private set; } = new();

    // What a click picks with the water tool: surfaces, calm zones or zones of waves.
    public WaterKind WaterPickKind { get; set; }

    // The water item chosen with the water tool.
    public WaterRef? SelectedWater { get; set; }

    public bool WaterPending => WaterEdits.Revision != _savedWaterRevision;

    // The water tool works on GTA V's water files.
    public bool CanEditWater => !IsOtherGame && World.Water is { Sources.Count: > 0 };

    private int _savedWaterRevision;

    private void LoadWaterEdits()
    {
        WaterEdits = new WaterEdits();
        SelectedWater = null;
        WaterDrawing = false;
        if (Project is { } project && Path.Combine(project.Folder, WaterEdits.FileName) is var file && File.Exists(file))
        {
            try
            {
                WaterEdits = WaterEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{WaterEdits.FileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedWaterRevision = WaterEdits.Revision;
    }

    private void SaveWaterEdits(MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        PlanWaterEdits(batch);
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{WaterEdits.FileName} : {ex.Message}");
        }
    }

    // eau.json is written into the project (the water files themselves go into the resource at the FiveM export).
    private void PlanWaterEdits(FileBatch batch)
    {
        if (Project is not { } project)
            return;
        string file = Path.Combine(project.Folder, WaterEdits.FileName);
        if (WaterEdits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, WaterEdits.ToJson());
    }

    // The water file of the FiveM export: null when the project does not change the water.
    public string? WaterXmlToExport => WaterEdits.IsEmpty || World.Water is not { Sources.Count: > 0 } water ? null : water.WriteXml(WaterEdits);

    // The item with the project's changes; null if it does not exist (any more).
    public WaterArea? WaterAreaOf(WaterRef item) => World.Water?.Current(item, WaterEdits);

    public bool IsWaterChanged(WaterRef item) => WaterEdits.TryGet(item, out _);

    // The water tool is drawing a new item (a rectangle dragged in the view).
    public bool WaterDrawing { get; set; }

    // How the project would hold an item with these values: nothing stored when they are the game's.
    private WaterState StoredWater(WaterRef item, WaterArea area) =>
        !WaterEdits.IsAdded(item) && World.Water?.Original(item) == area ? WaterState.Unchanged : new WaterState(area, false);

    private void AddWaterEdit(WaterRef item, WaterState before, WaterState after, string description)
    {
        if (!Features.Editing || before == after)
            return;
        var edit = new WaterAreaEdit(WaterEdits, item, before, after, description);
        edit.Redo();
        History.Add(edit);
    }

    // Gives the item new values (already rounded to the game's even metres) as one undo step.
    public void ChangeWater(WaterRef item, WaterArea before, WaterArea after, string description)
    {
        if (before == after || WaterAreaOf(item) is null)
            return;
        AddWaterEdit(item, StoredWater(item, before), StoredWater(item, after), description);
    }

    // A new surface or zone, chosen once added.
    public void AddWater(WaterArea area)
    {
        if (!CanEditWater)
            return;
        var item = WaterEdits.NewRef(area.Kind);
        AddWaterEdit(item, WaterState.Unchanged, new WaterState(area.Snapped(), false), area.Kind switch
        {
            WaterKind.Calm => L("eau : ajouter une zone de calme"),
            WaterKind.Waves => L("eau : ajouter une zone de vagues"),
            _ => L("eau : ajouter une surface"),
        });
        SelectedWater = item;
    }

    public void DeleteSelectedWater()
    {
        if (SelectedWater is not { } item || WaterAreaOf(item) is null)
            return;
        var before = WaterEdits.StateOf(item);
        var after = WaterEdits.IsAdded(item) ? WaterState.Unchanged : new WaterState(null, true);
        AddWaterEdit(item, before, after, L("eau : supprimer"));
        SelectedWater = null;
    }

    // Puts the item back as the game has it.
    public void ResetWater(WaterRef item)
    {
        if (World.Water?.Original(item) is { } original && WaterAreaOf(item) is { } current)
            ChangeWater(item, current, original, L("eau : remise comme dans le jeu"));
    }

    // Live change while a field is dragged (no undo step: ChangeWater is called on release).
    public void PreviewWater(WaterRef item, WaterArea area)
    {
        if (WaterAreaOf(item) is not null)
            WaterEdits.Set(item, StoredWater(item, area));
    }

    // The item under a ray from the camera: the surface hit first (its plane), or a zone at the height of the water there.
    public WaterRef? PickWater(System.Numerics.Vector3 origin, System.Numerics.Vector3 direction, WaterKind kind)
    {
        if (World.Water is not { } water)
            return null;
        WaterRef? best = null;
        float bestDistance = float.MaxValue;
        foreach (var (item, area) in water.Areas(WaterEdits))
        {
            if (item.Kind != kind)
                continue;
            float z = kind == WaterKind.Surface ? area.Z : WaterZoneHeight(water, area);
            if (MathF.Abs(direction.Z) < 1e-5f)
                continue;
            float t = (z - origin.Z) / direction.Z;
            if (t <= 0f || t >= bestDistance)
                continue;
            var hit = origin + direction * t;
            if (!area.Contains(hit.X, hit.Y))
                continue;
            // Zones overlap: the smallest one under the mouse wins.
            if (kind != WaterKind.Surface && best is { } chosen && water.Current(chosen, WaterEdits) is { } other
                && MathF.Abs(t - bestDistance) < 0.01f && Area(other) <= Area(area))
                continue;
            (best, bestDistance) = (item, t);
        }
        return best;

        static float Area(WaterArea a) => (a.MaxX - a.MinX) * (a.MaxY - a.MinY);
    }

    // Zones have no height of their own: drawn and picked at the water's height at their centre (the sea's otherwise).
    public static float WaterZoneHeight(WaterMap water, WaterArea area) =>
        water.HeightAt(area.Center.X, area.Center.Y) ?? water.OceanHeight;

    // The checks of the project's water before a FiveM export (WaterCheck), the ground taken from the collisions.
    public List<WaterCheck.Issue> CheckWater()
    {
        if (WaterEdits.IsEmpty || World.Water is not { } water)
            return [];
        var all = water.Areas(WaterEdits).ToList();
        Func<System.Numerics.Vector3, float?>? ground = World.Collisions is null ? null : GroundHeightAt;
        return WaterCheck.Check(all, item => WaterEdits.IsAdded(item) || WaterEdits.TryGet(item, out _), ground);
    }

    // Chooses an item with the water tool and brings the camera above it.
    public void ShowWater(WaterRef item)
    {
        if (World.Water is not { } water || WaterAreaOf(item) is not { } area)
            return;
        Tool = TransformTool.Water;
        WaterPickKind = item.Kind;
        SelectedWater = item;
        float z = item.Kind == WaterKind.Surface ? area.Z : WaterZoneHeight(water, area);
        float radius = System.Numerics.Vector2.Distance(area.Min, area.Max) / 2f;
        FocusOn(new System.Numerics.Vector3(area.Center, z), MathF.Min(radius, 400f));
    }
}
