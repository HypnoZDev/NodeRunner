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

    // The item with the project's changes; null if it does not exist (any more).
    public WaterArea? WaterAreaOf(WaterRef item) => World.Water?.Current(item, WaterEdits);

    public bool IsWaterChanged(WaterRef item) => WaterEdits.TryGet(item, out _);

    // Gives the item new values (already rounded to the game's even metres) as one undo step.
    public void ChangeWater(WaterRef item, WaterArea before, WaterArea after, string description)
    {
        if (!Features.Editing || World.Water?.Original(item) is not { } original || before == after)
            return;
        WaterArea? Stored(WaterArea area) => area == original ? null : area;
        var edit = new WaterAreaEdit(WaterEdits, item, Stored(before), Stored(after), description);
        edit.Redo();
        History.Add(edit);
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
        if (World.Water?.Original(item) is { } original)
            WaterEdits.Set(item, area == original ? null : area);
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
}
