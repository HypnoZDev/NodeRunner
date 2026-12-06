using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Maps;
using NodeRunner.Render;

namespace NodeRunner.App.Ui;

// Tools > Cost of the view: what the game has to load where the camera is (objects, triangles, textures), measured in
// the background, with the share of the project; or the same for two places (camera bookmarks) side by side.
internal sealed class ViewCostWindow(AppState state)
{
    public const string Title = $"{Icons.Gauge}  Coût de la vue###ViewCost";
    private const float Width = 440f;

    // A place to measure: the camera as it is now, or a bookmark.
    private sealed record Place(Vector3 Position, float Yaw, float Pitch);

    private bool _open;
    private Task<ViewCost.Report[]>? _measuring;
    private bool _measuringBoth;
    private CancellationTokenSource? _cancel;
    private MapLibrary? _measuredMaps;
    private volatile int _done, _total, _step;
    private ViewCost.Report? _report;
    private (float Yaw, float Pitch) _measuredLook;
    private ViewCost.Report[]? _comparison;
    private Place[]? _compared;
    private string? _error;

    // 0 = the camera now, 1 to 9 = bookmark.
    private int _placeA, _placeB = 1;

    public bool IsOpen => _open;

    public void Toggle()
    {
        _open = !_open;
        if (!_open)
            _cancel?.Cancel();
    }

    public void Draw()
    {
        Finish();
        if (_measuring is not null && state.ShownMaps != _measuredMaps)
            _cancel?.Cancel(); // Another map: the measure would mix two.
        if (!_open)
            return;
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(Width, 0f), new Vector2(Width, float.MaxValue));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16, 14));
        bool visible = ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar();
        if (visible)
        {
            DrawContent();
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsKeyPressed(ImGuiKey.Escape))
                _open = false;
        }
        ImGui.End();
        if (!_open)
            _cancel?.Cancel();
    }

    private void DrawContent()
    {
        Widgets.Hint(L("Ce que le jeu doit charger autour de la caméra, avec ses propres distances d'affichage (ton réglage de distance n'est pas utilisé). Les modèles et les textures sont lus : quelques secondes."), wrap: true);
        ImGui.Spacing();

        if (_measuring is not null)
        {
            int total = _total, done = _done;
            string label = _measuringBoth
                ? L($"Endroit {(_step == 0 ? "A" : "B")} : {done} / {total} modèles")
                : L($"Lecture des modèles : {done} / {total}");
            ImGui.ProgressBar(total == 0 ? 0f : done / (float)total, new Vector2(-1f, 0f), label);
            if (Widgets.Button(L("Annuler"), width: -1))
                _cancel?.Cancel();
            return;
        }

        if (_error is { } error)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Width - 40f);
            ImGui.TextColored(UiTheme.Warning, error);
            ImGui.PopTextWrapPos();
        }
        if (_report is { } report)
            DrawReport(report);

        bool ready = state.ShownMaps is not null;
        ImGui.BeginDisabled(!ready);
        if (Widgets.PrimaryButton(_report is null ? L($"{Icons.Gauge}  Mesurer ici") : L($"{Icons.Gauge}  Mesurer à nouveau ici"), -1))
            Start([Here()], both: false);
        ImGui.EndDisabled();
        if (!ready)
            Widgets.Hint(L("La carte n'est pas encore chargée."));

        ImGui.Spacing();
        DrawComparison(ready);
    }

    private void DrawReport(ViewCost.Report report)
    {
        bool project = report.ProjectObjects > 0 || report.ProjectModels > 0 || state.Project is not null;
        string Share(long all, long ours) => project && ours > 0 ? L($"{Widgets.Count(all)} (dont {Widgets.Count(ours)} du projet)") : Widgets.Count(all);

        if (Widgets.Section(L("Mesure"), "viewcost_report"))
        {
            if (Widgets.BeginProperties("##viewcost", 0.42f))
            {
                var at = report.Camera;
                Widgets.PropertyText(L("Endroit"), L($"{at.X:0}, {at.Y:0}, {at.Z:0} à {report.Hour} h"),
                    L("Position de la caméra au moment de la mesure. Certains objets ne s'affichent qu'à certaines heures."));
                Widgets.PropertyText(L("Objets"), Share(report.Objects, report.ProjectObjects),
                    L("Objets que le jeu affiche autour de la caméra, devant comme derrière.\n« Du projet » : posés par une carte du projet ou dessinés avec un modèle qu'il ajoute."));
                Widgets.PropertyText(L("Détaillés / simplifiés"), $"{Widgets.Count(report.Detailed)} / {Widgets.Count(report.Simplified)}",
                    L("Détaillés : les vrais objets (HD). Simplifiés : les versions de loin (LOD, SLOD) qui remplacent des groupes d'objets."));
                Widgets.PropertyText(L("Dans le champ"), L($"{Widgets.Count(report.InView)} objets · {Widgets.Count(report.InViewTriangles)} triangles"),
                    L("Ceux que la caméra voit dans sa direction actuelle : le jeu ne dessine qu'eux, mais garde les autres en mémoire."));
                Widgets.PropertyText(L("Triangles"), Share(report.Triangles, report.ProjectTriangles),
                    L("Au niveau de détail le plus fin de chaque modèle : de loin, le jeu en dessine moins."));
                Widgets.PropertyText(L("Modèles différents"), Share(report.Models, report.ProjectModels),
                    L("Fichiers de modèles (.ydr, .ydd, .yft) que le jeu doit charger ici, chacun compté une fois."));
                Widgets.PropertyText(L("Textures différentes"), Share(report.Textures, report.ProjectTextures),
                    L("Chaque texture comptée une fois, même si plusieurs modèles s'en servent : couleur, relief et brillance."));
                string weight = project && report.ProjectTextureBytes > 0
                    ? L($"{Megabytes(report.TextureBytes)} Mo (dont {Megabytes(report.ProjectTextureBytes)} Mo du projet)")
                    : L($"{Megabytes(report.TextureBytes)} Mo");
                Widgets.PropertyText(L("Poids des textures"), weight, L("Taille des textures en mémoire, avec toutes leurs réductions (mipmaps)."));
                if (report.Unmeasured > 0)
                    Widgets.PropertyText(L("Non mesurés"), Widgets.Count(report.Unmeasured),
                        L("Objets dont le modèle est introuvable, illisible ou protégé par Asset Escrow : comptés comme objets, sans triangles ni textures."),
                        UiTheme.Warning);
                Widgets.PropertyText(L("Durée de la mesure"), L($"{report.Took.TotalSeconds:0.0} s"));
                Widgets.EndProperties();
            }
            if (Vector3.Distance(state.Camera.Position, report.Camera) > 20f)
            {
                Widgets.Hint(L("La caméra a bougé depuis la mesure."));
                if (Widgets.Button(L($"{Icons.Crosshair}  Revenir à l'endroit mesuré"), width: -1))
                {
                    state.Camera.Position = report.Camera;
                    (state.Camera.Yaw, state.Camera.Pitch) = _measuredLook;
                }
            }
        }
        ImGui.Spacing();
    }

    private void DrawComparison(bool ready)
    {
        if (!Widgets.Section(L("Comparer deux endroits"), "viewcost_compare", defaultOpen: false))
            return;
        Widgets.Hint(L("Mesure deux endroits l'un après l'autre (la vue actuelle ou un signet de caméra, Affichage > Signets de caméra) : ce qui change en allant de A à B."), wrap: true);
        ImGui.Spacing();

        var bookmarks = state.CameraBookmarks;
        if (!IsAvailable(_placeA, bookmarks))
            _placeA = 0;
        if (!IsAvailable(_placeB, bookmarks))
            _placeB = bookmarks.Keys.Where(k => k != _placeA).DefaultIfEmpty(0).Min();
        if (Widgets.BeginProperties("##viewcost_places", 0.2f))
        {
            DrawPlaceChoice("A", ref _placeA, bookmarks);
            DrawPlaceChoice("B", ref _placeB, bookmarks);
            Widgets.EndProperties();
        }
        if (bookmarks.Count == 0)
            Widgets.Hint(L("Aucun signet : Ctrl+Maj+1 à 9 enregistre la vue actuelle dans un signet."), wrap: true);

        bool different = _placeA != _placeB;
        ImGui.BeginDisabled(!ready || !different);
        if (Widgets.Button(L($"{Icons.Gauge}  Comparer"), width: -1))
            Start([PlaceOf(_placeA, bookmarks), PlaceOf(_placeB, bookmarks)], both: true);
        ImGui.EndDisabled();
        if (ready && !different)
            Widgets.Hint(L("Choisis deux endroits différents."));

        if (_comparison is [var a, var b] && _compared is [var placeA, var placeB])
            DrawComparisonTable(a, b, placeA, placeB);
    }

    private static bool IsAvailable(int choice, IReadOnlyDictionary<int, Configuration.CameraSettings> bookmarks) =>
        choice == 0 || bookmarks.ContainsKey(choice);

    private void DrawPlaceChoice(string name, ref int choice, IReadOnlyDictionary<int, Configuration.CameraSettings> bookmarks)
    {
        Widgets.Property(name);
        ImGui.SetNextItemWidth(-1f);
        if (!ImGui.BeginCombo($"##place{name}", PlaceLabel(choice, bookmarks)))
            return;
        if (ImGui.Selectable(PlaceLabel(0, bookmarks), choice == 0))
            choice = 0;
        foreach (int slot in bookmarks.Keys.Order())
        {
            if (ImGui.Selectable($"{PlaceLabel(slot, bookmarks)}##{name}{slot}", choice == slot))
                choice = slot;
        }
        ImGui.EndCombo();
    }

    private static string PlaceLabel(int choice, IReadOnlyDictionary<int, Configuration.CameraSettings> bookmarks) =>
        choice == 0 || !bookmarks.TryGetValue(choice, out var b)
            ? L("Vue actuelle")
            : L($"Signet {choice} : {b.X:0}, {b.Y:0}, {b.Z:0}");

    private Place Here() => new(state.Camera.Position, state.Camera.Yaw, state.Camera.Pitch);

    private Place PlaceOf(int choice, IReadOnlyDictionary<int, Configuration.CameraSettings> bookmarks) =>
        choice != 0 && bookmarks.TryGetValue(choice, out var b) ? new Place(new Vector3(b.X, b.Y, b.Z), b.Yaw, b.Pitch) : Here();

    private void DrawComparisonTable(ViewCost.Report a, ViewCost.Report b, Place placeA, Place placeB)
    {
        ImGui.Spacing();
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp;
        if (ImGui.BeginTable("##viewcost_table", 4, flags))
        {
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn("A", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("B", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn(L("Écart"), ImGuiTableColumnFlags.WidthStretch, 1.3f);
            ImGui.TableHeadersRow();
            Row(L("Objets"), a.Objects, b.Objects);
            Row(L("Détaillés"), a.Detailed, b.Detailed);
            Row(L("Simplifiés"), a.Simplified, b.Simplified);
            Row(L("Dans le champ"), a.InView, b.InView);
            Row(L("Triangles"), a.Triangles, b.Triangles);
            Row(L("Modèles différents"), a.Models, b.Models);
            Row(L("Textures différentes"), a.Textures, b.Textures);
            Row(L("Poids des textures"), a.TextureBytes, b.TextureBytes, megabytes: true);
            if (a.ProjectObjects > 0 || b.ProjectObjects > 0)
                Row(L("Objets du projet"), a.ProjectObjects, b.ProjectObjects);
            ImGui.EndTable();
        }

        int loaded = b.Shown.Count(e => !a.Shown.Contains(e));
        int unloaded = a.Shown.Count(e => !b.Shown.Contains(e));
        int kept = a.Shown.Count - unloaded;
        ImGui.Spacing();
        if (Widgets.BeginProperties("##viewcost_switch", 0.42f))
        {
            Widgets.PropertyText(L("En allant de A à B"), L($"{Widgets.Count(loaded)} objets chargés, {Widgets.Count(unloaded)} retirés"),
                L("Objets que le jeu doit charger en arrivant en B, et ceux de A qu'il retire (trop loin, ou remplacés par leur version détaillée ou simplifiée)."));
            Widgets.PropertyText(L("Communs aux deux"), Widgets.Count(kept), L("Objets affichés aux deux endroits : le jeu les garde."));
            Widgets.EndProperties();
        }

        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f;
        if (Widgets.Button(L($"{Icons.Crosshair}  Aller en A"), width: half))
            GoTo(placeA);
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.Crosshair}  Aller en B"), width: half))
            GoTo(placeB);
    }

    private static void Row(string name, long a, long b, bool megabytes = false)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(name);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(megabytes ? L($"{Megabytes(a)} Mo") : Widgets.Count(a));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(megabytes ? L($"{Megabytes(b)} Mo") : Widgets.Count(b));
        ImGui.TableNextColumn();
        long gap = b - a;
        if (gap == 0)
        {
            ImGui.TextDisabled("=");
            return;
        }
        string sign = gap > 0 ? "+" : "−";
        string amount = megabytes ? L($"{Megabytes(Math.Abs(gap))} Mo") : Widgets.Count(Math.Abs(gap));
        string share = a > 0 ? $" ({sign}{Math.Abs(gap) * 100.0 / a:0} %)" : "";
        ImGui.TextUnformatted($"{sign}{amount}{share}");
    }

    private static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):0.0}";

    private void GoTo(Place place)
    {
        state.Camera.Position = place.Position;
        state.Camera.Yaw = place.Yaw;
        state.Camera.Pitch = place.Pitch;
    }

    private void Start(Place[] places, bool both)
    {
        if (state.CostSources() is not { } sources)
            return;
        var camera = state.Camera;
        float aspect = state.ViewAspect;
        var views = places.Select(p => new Camera
        {
            Position = p.Position,
            Yaw = p.Yaw,
            Pitch = p.Pitch,
            FieldOfView = camera.FieldOfView,
            NearPlane = camera.NearPlane,
        }.ViewProjection(aspect)).ToArray();
        int hour = (int)state.TimeOfDay % 24;
        if (!both)
            _measuredLook = (places[0].Yaw, places[0].Pitch);
        // Taken now, on this thread: the maps of the project (added, saved or changed).
        HashSet<MapData> saving = state.IsOtherGame ? [] : [.. state.MapsToSave];
        bool IsProjectMap(MapData map) => map.IsCustom || map.IsSaved || saving.Contains(map);

        _error = null;
        _done = _total = _step = 0;
        _measuringBoth = both;
        _measuredMaps = sources.Maps;
        if (both)
            _compared = places;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _measuring = Task.Run(() =>
        {
            var reports = new ViewCost.Report[places.Length];
            for (int i = 0; i < places.Length; i++)
            {
                _step = i;
                reports[i] = ViewCost.Measure(sources, places[i].Position, views[i], hour, IsProjectMap, (done, total) =>
                {
                    _total = total;
                    _done = done;
                }, token);
            }
            return reports;
        }, token);
    }

    private void Finish()
    {
        if (_measuring is not { IsCompleted: true } task)
            return;
        _measuring = null;
        _measuredMaps = null;
        _cancel?.Dispose();
        _cancel = null;
        if (task.IsCanceled || task.Exception?.GetBaseException() is OperationCanceledException)
            return;
        if (task.Exception?.GetBaseException() is { } ex)
        {
            Diagnostics.ErrorLog.Add(L("Coût de la vue"), ex);
            _error = L($"La mesure n'a pas pu se faire :\n{ex.Message}");
            return;
        }
        if (_measuringBoth)
            _comparison = task.Result;
        else
            _report = task.Result[0];
    }
}
