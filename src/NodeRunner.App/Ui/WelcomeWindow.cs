using System.Numerics;
using ImGuiNET;

namespace NodeRunner.App.Ui;

// Welcome screen: shown once at first launch (then on demand, Help > Welcome screen): GTA V folder, start a project,
// recent projects, first steps.
internal sealed class WelcomeWindow(AppState state, MainUi ui, Action showShortcuts)
{
    public const string Title = "Bienvenue###Bienvenue";

    private const int RecentShown = 5;

    private bool _open;
    private bool _checkedStartup;

    public void Open()
    {
        _open = true;
        _recentInfo.Clear();
    }

    public void Draw()
    {
        if (!_checkedStartup)
        {
            _checkedStartup = true;
            _open = !state.Settings.WelcomeSeen || state.Settings.WelcomeAtStartup;
        }
        if (!_open)
            return;

        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(560f, 0f), ImGuiCond.Appearing);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(22, 18));
        bool wasOpen = _open;
        bool visible = ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.AlwaysAutoResize);
        ImGui.PopStyleVar();
        if (visible)
            DrawContent();
        ImGui.End();
        if (wasOpen && !_open)
            Close();
    }

    private void Close()
    {
        _open = false;
        if (!state.Settings.WelcomeSeen)
        {
            state.Settings.WelcomeSeen = true;
            state.SaveSettings();
        }
    }

    private void DrawContent()
    {
        const float width = 516f;
        ImGui.PushFont(UiTheme.TitleFont);
        ImGui.TextUnformatted(L($"Bienvenue dans {Program.Name}"));
        ImGui.PopFont();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextColored(UiTheme.TextMuted, L("Voir, modifier et exporter la carte de GTA V pour FiveM. Trois étapes pour commencer :"));
        ImGui.PopTextWrapPos();

        // 1. GTA V folder.
        Step("1", L("Dossier de GTA V"));
        if (state.Game is { } game)
        {
            ImGui.TextColored(UiTheme.Success, $"{Icons.Check}  " + L("Trouvé"));
            ImGui.SameLine();
            ImGui.TextColored(UiTheme.TextMuted, Widgets.Fit(game.FolderPath, width - ImGui.GetCursorPosX() + ImGui.GetStyle().WindowPadding.X));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                ImGui.SetTooltip(game.FolderPath);
        }
        else
        {
            ImGui.TextColored(UiTheme.Warning, $"{Icons.TriangleAlert}  " + L("GTA V n'a pas été trouvé automatiquement."));
            if (Widgets.PrimaryButton(L($"{Icons.FolderOpen}  Choisir le dossier de GTA V..."), width))
                ui.BrowseGameFolderRequested = true;
        }

        // 2. Project.
        Step("2", L("Un projet"));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextColored(UiTheme.TextMuted, L("Un projet = un dossier avec vos modifications, prêt à devenir une ressource FiveM."));
        ImGui.PopTextWrapPos();
        float third = (width - ImGui.GetStyle().ItemSpacing.X * 2f) / 3f;
        if (Widgets.PrimaryButton(L($"{Icons.FolderPlus}  Nouveau projet"), third))
        {
            ui.ProjectWindow.Open();
            Close();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            ImGui.SetTooltip("Ctrl+N");
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.FolderOpen}  Ouvrir un projet"), "Ctrl+O", third))
        {
            ui.OpenProjectRequested = true;
            Close();
        }
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.ArrowDownToLine}  Importer un mapping"),
                L("Ouvre le mapping de quelqu'un d'autre (ressource FiveM, dossier stream, .oiv, .zip) dans un nouveau projet.\nAstuce : on peut aussi le glisser sur la fenêtre."), third))
        {
            ui.ImportMappingRequested = true;
            Close();
        }

        var recent = state.Settings.RecentProjects
            .Where(f => !string.Equals(f, state.Project?.Folder, StringComparison.OrdinalIgnoreCase) && NodeRunner.Editor.MapProject.Exists(f))
            .Take(RecentShown).ToList();
        if (recent.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(UiTheme.TextMuted, L("Projets récents"));
            foreach (var folder in recent)
                DrawRecent(folder, width);
        }
        else
        {
            ImGui.Spacing();
            Widgets.Hint(L("Sans projet, vous pouvez déjà vous promener sur la carte et regarder les objets."), wrap: true);
        }

        // 3. First steps.
        Step("3", L("Premiers pas"));
        var keys = state.Keys;
        string moveKeys = keys.MoveText();
        Tip(L($"{moveKeys} + clic droit maintenu"), L("se déplacer et regarder autour (Maj = plus vite)"));
        Tip(L("Clic gauche"), L("sélectionner un objet, ses propriétés s'affichent à droite"));
        Tip(L("Clic droit sur un objet"), L("menu rapide (aller à, copier la position, supprimer...)"));
        Tip($"{keys.First(Input.KeyAction.ToolMove) ?? "-"} / {keys.First(Input.KeyAction.ToolRotate) ?? "-"} / {keys.First(Input.KeyAction.ToolScale) ?? "-"}", L("déplacer, tourner, mettre à l'échelle avec les poignées"));
        Tip(keys.First(Input.KeyAction.Search) ?? "-", L("rechercher un objet, un YMAP ou une position FiveM"));
        Tip("Ctrl+S", L("enregistrer, puis Ctrl+E pour exporter en ressource FiveM"));
        if (Widgets.Button(L("Tous les raccourcis clavier (F1)"), null, width))
            showShortcuts();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        bool atStartup = state.Settings.WelcomeAtStartup;
        if (ImGui.Checkbox(L("Afficher à chaque démarrage"), ref atStartup))
        {
            state.Settings.WelcomeAtStartup = atStartup;
            state.SaveSettings();
        }
        ImGui.SetItemTooltip(L("Toujours disponible dans Aide > Écran d'accueil."));
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetStyle().WindowPadding.X + width - 120f);
        if (Widgets.PrimaryButton(L("Commencer"), 120f))
            Close();
    }

    // Name and details of each recent project, read once per opening of the window.
    private readonly Dictionary<string, (string Name, string Details)> _recentInfo = new(StringComparer.OrdinalIgnoreCase);

    // A recent project on two lines: name and when it was last opened, then its size and map. A click opens it with
    // the camera where it was left.
    private void DrawRecent(string folder, float width)
    {
        if (!_recentInfo.TryGetValue(folder, out var info))
            _recentInfo[folder] = info = Describe(folder);
        var spot = state.SpotOf(folder);
        float line = ImGui.GetTextLineHeight();
        var at = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.Selectable($"##recent_{folder}", false, ImGuiSelectableFlags.None, new Vector2(width, line * 2f + 6f));
        bool hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var textColor = Widgets.Col(ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
        var muted = Widgets.Col(UiTheme.TextMuted);
        drawList.AddText(at + new Vector2(4f, 2f), Widgets.Col(UiTheme.AccentText), Icons.FolderOpen);
        float textX = 4f + ImGui.CalcTextSize(Icons.FolderOpen).X + 8f;
        drawList.AddText(UiTheme.SemiboldFont, ImGui.GetFontSize(), at + new Vector2(textX, 2f), textColor, info.Name);
        if (spot?.LastOpened is { } when)
        {
            string ago = Ago(when);
            float agoWidth = ImGui.CalcTextSize(ago).X;
            drawList.AddText(at + new Vector2(width - agoWidth - 6f, 2f), muted, ago);
        }
        var details = new List<string>();
        if (spot?.Objects is { } objects)
            details.Add(L($"{objects} objet(s)"));
        if (spot?.GameMaps is { } gameMaps and > 0)
            details.Add(L($"{gameMaps} YMAP du jeu modifié(s)"));
        if (info.Details.Length > 0)
            details.Add(info.Details);
        if (details.Count > 0)
            drawList.AddText(at + new Vector2(textX, line + 4f), muted, Widgets.Fit(string.Join("  ·  ", details), width - textX - 6f));
        if (hovered)
        {
            ImGui.SetTooltip(spot?.Camera is not null
                ? folder + "\n" + L("Clic : ouvrir et reprendre là où vous vous étiez arrêté (caméra comprise).")
                : folder);
        }
        if (clicked)
        {
            ui.RecentProjectRequested = folder;
            ui.ResumeCamera = true;
            Close();
        }
    }

    private static (string Name, string Details) Describe(string folder)
    {
        try
        {
            var project = NodeRunner.Editor.MapProject.Load(folder);
            string map = project.MapVersion == Data.FileSystem.MapVersion.SinglePlayer ? L("carte solo") : L("carte Multijoueur");
            return (project.Name, project.LastDlcPack is { Length: > 0 } dlc ? $"GTA V · {map} · {dlc}" : $"GTA V · {map}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return (Path.GetFileName(folder), "");
        }
    }

    // "aujourd'hui 14:32", "hier", "il y a 3 jours", then the date.
    private static string Ago(DateTime when)
    {
        int days = (DateTime.Today - when.Date).Days;
        return days switch
        {
            <= 0 => L($"aujourd'hui {when:HH:mm}"),
            1 => L($"hier {when:HH:mm}"),
            < 7 => L($"il y a {days} jours"),
            _ => when.ToString("d"),
        };
    }

    private static void Step(string number, string title)
    {
        ImGui.Dummy(new Vector2(0, 8));
        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextColored(UiTheme.AccentText, number);
        ImGui.SameLine();
        ImGui.TextUnformatted(title);
        ImGui.PopFont();
        ImGui.Dummy(new Vector2(0, 2));
    }

    private static void Tip(string keys, string action)
    {
        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextUnformatted(keys);
        ImGui.PopFont();
        ImGui.SameLine(0, 8);
        ImGui.TextColored(UiTheme.TextMuted, action);
    }
}
