using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Maps;

namespace NodeRunner.App.Ui;

// Tools > Cost of the view: what the game has to load where the camera is (objects, triangles, textures), measured in
// the background, with the share of the project.
internal sealed class ViewCostWindow(AppState state)
{
    public const string Title = $"{Icons.Gauge}  Coût de la vue###ViewCost";
    private const float Width = 440f;

    private bool _open;
    private Task<ViewCost.Report>? _measuring;
    private CancellationTokenSource? _cancel;
    private MapLibrary? _measuredMaps;
    private volatile int _done, _total;
    private ViewCost.Report? _report;
    private (float Yaw, float Pitch) _measuredLook;
    private string? _error;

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
            ImGui.ProgressBar(total == 0 ? 0f : done / (float)total, new Vector2(-1f, 0f), L($"Lecture des modèles : {done} / {total}"));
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
            Start();
        ImGui.EndDisabled();
        if (!ready)
            Widgets.Hint(L("La carte n'est pas encore chargée."));
    }

    private void DrawReport(ViewCost.Report report)
    {
        bool project = report.ProjectObjects > 0 || report.ProjectModels > 0 || state.Project is not null;
        string Share(long all, long ours) => project && ours > 0 ? L($"{Widgets.Count(all)} (dont {Widgets.Count(ours)} du projet)") : Widgets.Count(all);
        static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):0.0}";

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

    private void Start()
    {
        if (state.CostSources() is not { } sources)
            return;
        var camera = state.Camera;
        var position = camera.Position;
        var viewProjection = camera.ViewProjection(state.ViewAspect);
        int hour = (int)state.TimeOfDay % 24;
        _measuredLook = (camera.Yaw, camera.Pitch);
        // Taken now, on this thread: the maps of the project (added, saved or changed).
        HashSet<MapData> saving = state.IsOtherGame ? [] : [.. state.MapsToSave];
        bool IsProjectMap(MapData map) => map.IsCustom || map.IsSaved || saving.Contains(map);

        _error = null;
        _done = _total = 0;
        _measuredMaps = sources.Maps;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _measuring = Task.Run(() => ViewCost.Measure(sources, position, viewProjection, hour, IsProjectMap, (done, total) =>
        {
            _total = total;
            _done = done;
        }, token), token);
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
        _report = task.Result;
    }
}
