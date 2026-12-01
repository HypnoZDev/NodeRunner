using System.Numerics;
using ImGuiNET;
using NodeRunner.App.Input;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.App.Ui;

// Bar under the menu: project (with its menu), game folder, save, undo / redo, map version (multiplayer or story
// mode) and "map after this DLC", global search (Ctrl+K).
internal sealed class Toolbar(AppState state, Action drawProjectMenu, Action browseGameFolder, Action openSearch, Action save, Action export, Action toggleOnline)
{
    private const float PaddingY = 5f;

    private IReadOnlyList<DlcPackInfo> _knownPacks = [];

    public Action? ToggleLibrary { get; init; }
    public Func<bool>? IsLibraryShown { get; init; }

    // Manhunt 2: the list of its levels.
    public Action? ToggleLevels { get; init; }

    // GTA V: send the project to the mapper's FiveM server (or set the link up first).
    public Action? TestInFiveM { get; init; }
    public Func<string>? TestInFiveMTip { get; init; }

    // The tip reads the server's files: refreshed now and then, not every frame.
    private string _fiveMTip = "";
    private double _fiveMTipAt = double.MinValue;

    public void Draw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, PaddingY));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, UiTheme.Chrome);
        if (DockLayout.BeginSideBar("##toolbar", ImGuiDir.Up, ImGui.GetFrameHeight() + PaddingY * 2))
            DrawContent();
        ImGui.End();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(2);
    }

    private void DrawContent()
    {
        // Other games: projects (FiveM resources) and the GTA V folder have nothing to do with what is shown.
        if (!state.IsOtherGame)
        {
            DrawProject();
            Widgets.ToolbarSeparator();
            if (Widgets.ToolbarButton(Icons.HardDrive, "GTA V", L("Choisir le dossier d'installation de GTA V")))
                browseGameFolder();
            Widgets.ToolbarSeparator();
        }
        // Read-only games: nothing to save, export, undo, place from the library, nor share Online.
        if (state.Features.Editing)
            DrawEditing();
        DrawGameAndTools();
    }

    private void DrawEditing()
    {
        var history = state.History;
        string saveTip = state.Project is { } project
            ? L($"Enregistrer les fichiers modifiés dans le projet « {project.Name} » (Ctrl+S)")
            : L("Enregistrer les fichiers modifiés (Ctrl+S) : un projet sera créé d'abord");
        if (state.Online.IsGuest)
            saveTip = L("Session Online : c'est l'hôte qui enregistre le projet.");
        if (Widgets.IconButton(Icons.Save, "save", saveTip, history.HasUnsavedChanges && !state.Online.IsGuest, active: false))
            save();
        ImGui.SameLine();
        if (Widgets.IconButton(Icons.Package, "export", L("Exporter en ressource FiveM (fxmanifest.lua + YMAP dans « stream »)"), state.MapsToExport.Count > 0 || state.PathAreasToSave.Count > 0 || state.ScenarioRegionsToSave.Count > 0 || state.InteriorFilesToExport.Count > 0 || !state.OccluderEdits.IsEmpty || state.ProjectFileCount > 0))
            export();
        ImGui.SameLine();
        if (Widgets.IconButton(Icons.Undo, "undo", history.NextUndo is { } undo ? L($"Annuler : {undo.Description} (Ctrl+Z)") : L("Annuler (Ctrl+Z)"), history.CanUndo))
            state.Undo();
        ImGui.SameLine();
        if (Widgets.IconButton(Icons.Redo, "redo", history.NextRedo is { } redo ? L($"Rétablir : {redo.Description} (Ctrl+Y)") : L("Rétablir (Ctrl+Y)"), history.CanRedo))
            state.Redo();
        Widgets.ToolbarSeparator();
    }

    private void DrawGameAndTools()
    {
        // Flat combo arrows, same colour as the field.
        ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg]);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBgHovered]);
        if (state.IsGta4)
        {
            DrawGta4Episode();
        }
        else if (state.IsClassic)
        {
            DrawClassicGame();
        }
        else if (state.IsRdr || state.IsManhunt2)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"{Icons.Globe}  {state.Other!.GameName}");
            if (state.IsManhunt2)
            {
                ImGui.SameLine();
                string shown = Mh2LevelsWindow.Shown(state);
                if (Widgets.ToolbarButton(Icons.MapPinned, shown.Length > 0 ? shown : L("Niveaux"), L("Choisir le niveau de Manhunt 2 à afficher")))
                    ToggleLevels?.Invoke();
            }
        }
        else
        {
            DrawMapVersion();
            ImGui.SameLine();
            DrawDlcChoice();
        }
        ImGui.PopStyleColor(2);

        Widgets.ToolbarSeparator();
        if (Widgets.ToolbarButton(Icons.Search, L("Rechercher"), L("Rechercher un objet, un YMAP, un type ou aller à une position FiveM (Ctrl+K)")))
            openSearch();
        if (state.Features.Editing)
        {
            ImGui.SameLine();
            if (Widgets.ToolbarButton(Icons.LibraryBig, L("Bibliothèque"), L("Bibliothèque de props addons : vignettes, packs, favoris ; glisser un prop dans la vue 3D pour le placer."),
                active: IsLibraryShown?.Invoke() == true))
                ToggleLibrary?.Invoke();
        }

        if (state.Features.Online)
            DrawOnline();
        DrawPlay();
    }

    private void DrawOnline()
    {
        Widgets.ToolbarSeparator();
        var online = state.Online;
        const string team = "NRS Online";
        string onlineLabel = online.Session is { IsOver: false } session ? $"{team} · {session.Participants.Count}" : online.IsPreparing ? $"{team}..." : team;
        if (Widgets.ToolbarButton(Icons.Users, onlineLabel,
                L("Travailler à plusieurs sur la même carte en direct (NodeRunner Online, jusqu'à 5 personnes), le projet restant sur le PC de l'hôte."),
                active: online.IsActive))
            toggleOnline();
        // Animated only while something is under way.
        if (online.IsPreparing)
            DrawGlow();
    }

    // "Walk in 3D" and "Test in FiveM" side by side, in the middle of the bar when there is room (after the other
    // buttons otherwise): one stays in NodeRunner, the other goes to the real game.
    private void DrawPlay()
    {
        bool play = state.Features.Play;
        bool fiveM = TestInFiveM is not null && state.Features.Editing && state.Features.Gta5Exports;
        if (!play && !fiveM)
            return;
        string walk = L("Parcourir en 3D");
        string test = L("Tester dans FiveM");
        var padding = ImGui.GetStyle().FramePadding.X * 2f;
        float width = (play ? ImGui.CalcTextSize($"{Icons.Play}  {walk}").X + padding : 0f)
                      + (fiveM ? ImGui.CalcTextSize($"{Icons.Monitor}  {test}").X + padding : 0f)
                      + (play && fiveM ? ImGui.GetStyle().ItemSpacing.X : 0f);
        float centre = (ImGui.GetWindowWidth() - width) * 0.5f;
        ImGui.SameLine();
        if (centre > ImGui.GetCursorPosX() + 16f)
            ImGui.SetCursorPosX(centre);
        else
            Widgets.ToolbarSeparator();
        if (play)
        {
            bool ready = state.PlayGame?.Data is not null && !state.MapCovered;
            string keys = state.Keys.First(KeyAction.Play) is { } key ? $" ({key})" : "";
            string tip = ready
                ? L($"Marcher sur la carte avec un personnage, dans NodeRunner (mode Play){keys} : {state.Keys.MoveText()} pour se déplacer, Maj pour sprinter, Alt pour marcher, Espace pour sauter ou grimper, Échap pour revenir.")
                : state.MapCovered ? L("Revenez d'abord à l'onglet Carte.") : L("La carte est en cours de chargement.");
            if (Widgets.ToolbarButton(Icons.Play, walk, tip, ready, active: true))
                state.PlayRequest = true;
        }
        if (fiveM)
        {
            if (play)
                ImGui.SameLine();
            double now = ImGui.GetTime();
            if (now - _fiveMTipAt > 1.0)
                (_fiveMTip, _fiveMTipAt) = (TestInFiveMTip?.Invoke() ?? "", now);
            if (Widgets.ToolbarButton(Icons.Monitor, test, _fiveMTip))
                TestInFiveM!();
        }
    }

    // Eye-catcher on the Online button while a session is being prepared: pulsing accent halo and a light sweep.
    private static void DrawGlow()
    {
        var drawList = ImGui.GetWindowDrawList();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        float rounding = ImGui.GetStyle().FrameRounding;
        float t = (float)ImGui.GetTime();
        float pulse = 0.5f + 0.5f * MathF.Sin(t * 2.6f);

        for (int i = 3; i >= 1; i--)
            drawList.AddRect(min - new Vector2(i, i), max + new Vector2(i, i),
                Widgets.Col(UiTheme.Accent with { W = (0.10f + 0.22f * pulse) / i }), rounding + i, ImDrawFlags.None, 1.5f);
        drawList.AddRect(min, max, Widgets.Col(UiTheme.AccentText with { W = 0.45f + 0.45f * pulse }), rounding, ImDrawFlags.None, 1f);

        const float period = 3.2f, sweep = 0.9f, band = 26f;
        float phase = t % period;
        if (phase < sweep)
        {
            float x = min.X - band + (max.X - min.X + band * 2) * (phase / sweep);
            uint clear = Widgets.Col(new Vector4(1f, 1f, 1f, 0f));
            uint light = Widgets.Col(new Vector4(1f, 1f, 1f, 0.22f));
            drawList.PushClipRect(min, max, true);
            drawList.AddRectFilledMultiColor(new Vector2(x - band * 0.5f, min.Y), new Vector2(x, max.Y), clear, light, light, clear);
            drawList.AddRectFilledMultiColor(new Vector2(x, min.Y), new Vector2(x + band * 0.5f, max.Y), light, clear, clear, light);
            drawList.PopClipRect();
        }
    }

    private void DrawProject()
    {
        var project = state.Project;
        string label = project is null ? L("Aucun projet") : Widgets.Fit(project.Name, 220f);
        if (Widgets.ToolbarButton(Icons.FolderOpen, $"{label}  {Icons.ChevronDown}",
                project is null ? L("Aucun projet ouvert : nouveau projet, ouvrir, projets récents") : L($"Projet « {project.Name} »\n{project.Folder}")))
        {
            ImGui.SetNextWindowPos(new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y + 2f));
            ImGui.OpenPopup("##project_menu");
        }
        if (ImGui.BeginPopup("##project_menu"))
        {
            drawProjectMenu();
            ImGui.EndPopup();
        }
    }

    private void DrawMapVersion()
    {
        var current = state.Settings.MapVersion;
        ImGui.SetNextItemWidth(200);
        if (ImGui.BeginCombo("##map_version", $"{Icons.Globe}  {VersionName(current)}"))
        {
            if (ImGui.Selectable(VersionName(MapVersion.Multiplayer), current == MapVersion.Multiplayer))
                SetMapSelection(MapVersion.Multiplayer, state.Settings.LastDlcPack);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L("Carte du mode en ligne, utilisée par FiveM : ajoute les modifications de carte des DLC\n(centre-ville des Braquages, appartements...)."));
            if (ImGui.Selectable(VersionName(MapVersion.SinglePlayer), current == MapVersion.SinglePlayer))
                SetMapSelection(MapVersion.SinglePlayer, state.Settings.LastDlcPack);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L("Carte du mode histoire."));
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L("Version de la carte"));
    }

    // GTA IV or one of its episodes: each has its own version of the map.
    private void DrawGta4Episode()
    {
        var gta4 = state.Gta4;
        var current = gta4.Episode;
        ImGui.SetNextItemWidth(230);
        ImGui.BeginDisabled(!gta4.IsLoaded);
        if (ImGui.BeginCombo("##gta4_episode", $"{Icons.Globe}  {Gta4World.EpisodeName(current)}"))
        {
            foreach (var episode in gta4.InstalledEpisodes)
            {
                if (ImGui.Selectable(Gta4World.EpisodeName(episode), episode == current) && episode != current)
                {
                    state.Settings.Gta4Episode = episode;
                    state.SaveSettings();
                    gta4.SetEpisode(episode);
                }
            }
            ImGui.EndCombo();
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(L("Carte affichée : GTA IV ou l'un de ses épisodes (Episodes from Liberty City),\nqui changent certains quartiers."));
    }

    // The game of the trilogy shown; another one is opened in its place (its own camera, colour and map).
    private void DrawClassicGame()
    {
        var classic = state.Classic;
        ImGui.SetNextItemWidth(200);
        ImGui.BeginDisabled(classic.IsBusy || state.GameSwitchRequest is not null);
        if (ImGui.BeginCombo("##classic_game", $"{Icons.Globe}  {classic.GameName}"))
        {
            foreach (var game in state.ClassicFolders.Keys.Order())
            {
                var kind = NodeRunner.App.Configuration.GameKinds.Kind(game);
                if (ImGui.Selectable(NodeRunner.Data.Installation.ClassicInstallLocator.DisplayName(game), kind == state.ActiveGame)
                    && kind != state.ActiveGame)
                    state.GameSwitchRequest = kind;
            }
            ImGui.EndCombo();
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(L("Jeu de la trilogie affiché : GTA III, Vice City ou San Andreas."));
    }

    public static string VersionName(MapVersion version) =>
        version == MapVersion.Multiplayer ? L("Multijoueur / FiveM") : L("Solo");

    // Map as it was after a given DLC pack: previous / next buttons and the list of the packs, in the order the game
    // applies them.
    private void DrawDlcChoice()
    {
        if (state.World.Content is { AllPacks.Count: > 0 } content)
            _knownPacks = content.AllPacks;
        if (_knownPacks.Count == 0)
            return;

        var packs = _knownPacks;
        string? selected = state.Settings.LastDlcPack;
        int index = selected is null ? -1 : packs.ToList().FindIndex(p => p.Name.Equals(selected, StringComparison.OrdinalIgnoreCase));
        int shown = index < 0 ? packs.Count - 1 : index; // "All" is the last pack.

        if (Widgets.IconButton(Icons.ChevronLeft, "dlc_previous", L("DLC précédent : la carte telle qu'elle était avant celui-ci."), shown > 0))
            SetMapSelection(state.Settings.MapVersion, packs[shown - 1].Name);
        ImGui.SameLine(0, 2);

        string label = index < 0
            ? L($"{Icons.Blocks}  Tous les DLC ({packs.Count})")
            : $"{Icons.Blocks}  {index + 1}. {packs[index].DisplayName}";
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("##dlc", label, ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.Selectable(L($"Tous ({packs.Count})"), index < 0))
                SetMapSelection(state.Settings.MapVersion, null);
            for (int i = 0; i < packs.Count; i++)
            {
                if (ImGui.Selectable($"{i + 1}. {packs[i].DisplayName}##{packs[i].Name}", i == index))
                    SetMapSelection(state.Settings.MapVersion, i == packs.Count - 1 ? null : packs[i].Name);
                if (i == index)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L("Carte telle qu'elle était après ce DLC (les suivants sont ignorés),\ndans l'ordre où le jeu applique les DLC."));
        ImGui.SameLine(0, 2);

        if (Widgets.IconButton(Icons.ChevronRight, "dlc_next", L("DLC suivant."), index >= 0))
            SetMapSelection(state.Settings.MapVersion, shown + 1 >= packs.Count - 1 ? null : packs[shown + 1].Name);
    }

    private void SetMapSelection(MapVersion version, string? lastPack) => state.SetMapSelection(version, lastPack);
}
