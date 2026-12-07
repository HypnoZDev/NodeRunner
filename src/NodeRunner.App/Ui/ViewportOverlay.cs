using System.Numerics;
using ImGuiNET;
using NodeRunner.App.Input;
using NodeRunner.App.World;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// Elements floating over the 3D view: a bar centred at the top (tools, grid, layers menu, camera menu) and an
// orientation indicator in the bottom left corner (world axes as seen from the camera).
internal sealed class ViewportOverlay(AppState state, CameraController cameraController)
{
    private const float Margin = 12f;
    private const float AxesRadius = 34f;
    private const float BarPadding = 5f;
    private const ImGuiWindowFlags OverlayFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoDocking
        | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoBackground
        | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove;

    private static (string Label, string Icon, string[] Layers)[] LayerGroups =>
    [
        (L("Modèles 3D"), Icons.Box, [ModelLayer.LayerName]),
        (L("Eau"), Icons.Waves, [WaterLayer.LayerName]),
        (L("Herbe"), Icons.TreePine, [GrassLayer.LayerName]),
        (L("Boîtes des objets"), Icons.Boxes, EntityBoxLayer.Categories.Select(EntityBoxLayer.LayerName).ToArray()),
        (L("Pathnodes (routes)"), Icons.Route, PathNodeLayer.Categories.Select(PathNodeLayer.LayerName).ToArray()),
        (L("Points de scénario"), Icons.Drama, ScenarioLayer.Categories.Select(ScenarioLayer.LayerName).ToArray()),
        (L("Navmesh"), Icons.Footprints, NavMeshLayer.Surfaces.Select(NavMeshLayer.LayerName).Append(NavMeshLayer.OutlinesLayer).ToArray()),
        (L("Collisions"), Icons.Mountain, CollisionLayer.Surfaces.Select(CollisionLayer.LayerName).ToArray()),
        (L("Salles et portails"), Icons.House, RoomLayer.Parts.Select(RoomLayer.LayerName).ToArray()),
        (L("Occlusion"), Icons.ScanEye, OcclusionLayer.Parts.Select(OcclusionLayer.LayerName).ToArray()),
        (L("Véhicules garés"), Icons.Car, [CarGeneratorLayer.LayerName]),
        (L("Zones de timecycle"), Icons.Sunset, [TimecycleLayer.LayerName]),
        (L("Lumières LOD"), Icons.Moon, [LodLightLayer.LayerName]),
        (L("Zones audio"), Icons.AudioLines, [AudioZoneLayer.ZonesLayerName, AudioZoneLayer.EmittersLayerName]),
        (L("Voies ferrées"), Icons.TrainFront, [TrainTrackLayer.LayerName]),
    ];

    private static readonly (Vector3 Direction, string Label, Vector4 Color)[] Axes =
    [
        (Vector3.UnitX, "X", UiTheme.AxisX),
        (Vector3.UnitY, "Y", UiTheme.AxisY),
        (Vector3.UnitZ, "Z", UiTheme.AxisZ),
    ];

    public void Draw()
    {
        var (position, size) = DockLayout.SceneArea;
        if (size.X < 200f || size.Y < 120f)
            return; // 3D view too small for floating buttons.

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(BarPadding, BarPadding));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2, 4));

        ImGui.SetNextWindowPos(new Vector2(position.X + size.X * 0.5f, position.Y + Margin), ImGuiCond.Always, new Vector2(0.5f, 0f));
        if (ImGui.Begin("##viewport_bar", OverlayFlags))
        {
            // Pill shape: fully rounded ends.
            OverlayStyle.WindowBackground(OverlayStyle.ButtonSize * 0.5f + BarPadding);
            DrawBar();
        }
        ImGui.End();

        ImGui.SetNextWindowPos(new Vector2(position.X + Margin, position.Y + size.Y - Margin), ImGuiCond.Always, new Vector2(0f, 1f));
        if (ImGui.Begin("##viewport_axes", OverlayFlags | ImGuiWindowFlags.NoInputs))
            DrawAxes();
        ImGui.End();

        ImGui.PopStyleVar(2);

        DrawBreadcrumb(position, size);
        DrawMergeLabels(position, size);
        if (state.Placing.IsActive)
            DrawPlacementHint(position, size);
        else if (state.PathTest.IsActive && !state.MapCovered)
            DrawPathTest(position, size);
        if (state.IsGta4)
            DrawGta4Notice(position, size);
        else if (state.IsClassic || state.IsRdr || state.IsManhunt2)
            DrawClassicNotice(position, size);
    }

    // The merge conflict looked at: a label over each version, a click on it chooses that version.
    private void DrawMergeLabels(Vector2 position, Vector2 size)
    {
        var ghosts = state.MergeGhosts;
        if (ghosts.Shown is not { } conflict || state.MapCovered || state.Play.IsActive)
            return;
        var viewProjection = state.Camera.ViewProjection(size.X / size.Y);
        var versions = ghosts.Versions();
        // A version deleted on one side has no place of its own: its label goes under the game's.
        var anchor = versions.FirstOrDefault(v => v.Choice == MergeChoice.Game).Placement;
        var used = new List<Vector2>();
        for (int i = 0; i < versions.Count; i++)
        {
            var version = versions[i];
            var placement = version.Placement ?? anchor;
            if (placement is not { } where)
                continue;
            var top = Vector3.Transform(new Vector3((ghosts.BoundsMin.X + ghosts.BoundsMax.X) * 0.5f, (ghosts.BoundsMin.Y + ghosts.BoundsMax.Y) * 0.5f,
                ghosts.BoundsMax.Z), MergeGhosts.Transform(where));
            var clip = Vector4.Transform(new Vector4(top, 1f), viewProjection);
            if (clip.W < 0.01f)
                continue;
            var at = position + new Vector2((clip.X / clip.W * 0.5f + 0.5f) * size.X, (0.5f - clip.Y / clip.W * 0.5f) * size.Y);
            // Labels of versions standing at the same place go one under the other.
            while (used.Any(u => Vector2.DistanceSquared(u, at) < 26f * 26f * UiTheme.Scale * UiTheme.Scale))
                at.Y += 28f * UiTheme.Scale;
            used.Add(at);
            if (at.X < position.X || at.Y < position.Y || at.X > position.X + size.X || at.Y > position.Y + size.Y)
                continue;

            string name = version.Choice switch
            {
                MergeChoice.Game => L("Jeu d'origine"),
                MergeChoice.Theirs => L("Leur version"),
                _ => L("Ma version"),
            };
            if (version.Placement is null)
                name += L(" : supprimé");
            bool chosen = conflict.Choice == version.Choice;
            ImGui.SetNextWindowPos(at, ImGuiCond.Always, new Vector2(0.5f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 4f));
            if (ImGui.Begin($"##merge_label{i}", OverlayFlags))
            {
                var color = MainForm.MergeColor(version.Choice);
                ImGui.PushStyleColor(ImGuiCol.Button, chosen ? color with { W = 0.85f } : new Vector4(0.08f, 0.09f, 0.11f, 0.85f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, color with { W = 0.65f });
                ImGui.PushStyleColor(ImGuiCol.Text, chosen ? new Vector4(0.05f, 0.05f, 0.06f, 1f) : color);
                if (ImGui.Button((chosen ? $"{Icons.Check}  " : "") + name + $"##merge_pick{i}"))
                    conflict.Choice = version.Choice;
                ImGui.PopStyleColor(3);
                ImGui.SetItemTooltip(chosen ? L("Version gardée pour cet objet") : L("Clic : garder cette version pour cet objet"));
            }
            ImGui.End();
            ImGui.PopStyleVar();
        }
    }

    // Set by the interface: show the Project panel, and a map in the Scene panel.
    public Action? ShowProject { get; set; }
    public Action<Data.Maps.MapData>? RevealMap { get; set; }

    private const int CrumbLength = 32;

    // Where the selection sits, top left: project > map > interior > object. Each part takes back up a level.
    private void DrawBreadcrumb(Vector2 position, Vector2 size)
    {
        if (size.X < 760f || state.MapCovered || state.Play.IsActive)
            return;
        var selection = state.Selection;
        if (selection is null && state.Project is null)
            return;
        var names = state.ShownNames ?? new Data.Hashing.HashNames();

        ImGui.SetNextWindowPos(new Vector2(position.X + Margin, position.Y + Margin), ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 6f));
        if (ImGui.Begin("##breadcrumb", OverlayFlags))
        {
            OverlayStyle.WindowBackground(8f);
            bool first = true;
            void Arrow()
            {
                if (!first)
                {
                    ImGui.SameLine(0, 6f);
                    ImGui.TextDisabled(Icons.ChevronRight);
                    ImGui.SameLine(0, 6f);
                }
                first = false;
            }

            if (state.Project is { } project)
            {
                Arrow();
                if (Crumb(Icons.FolderOpen, project.Name, L("Afficher le panneau Projet"), selection is null))
                    ShowProject?.Invoke();
            }
            if (selection is not null)
            {
                var owner = selection.Interior ?? selection;
                if (owner.Map is { } map)
                {
                    Arrow();
                    string mapName = map.FilePath is { } path ? Path.GetFileName(path) : $"0x{map.NameHash:X8}";
                    if (Crumb(Icons.Map, mapName, L("Montrer ce fichier dans le panneau Scène"), false))
                        RevealMap?.Invoke(map);
                }
                if (selection.Interior is { } interior)
                {
                    Arrow();
                    if (Crumb(Icons.House, names.Describe(interior.ArchetypeHash), L("Sélectionner l'intérieur qui contient cet objet"), false))
                        state.Select(interior);
                }
                Arrow();
                string name = names.Describe(selection.ArchetypeHash);
                if (state.SelectedEntities.Count > 1)
                    name += L($"  (+{state.SelectedEntities.Count - 1})");
                if (Crumb(selection.IsInterior ? Icons.House : Icons.Box, name, L("Aller à l'objet"), true))
                    state.FocusOn(selection);
            }
        }
        ImGui.End();
        ImGui.PopStyleVar();
    }

    // One part of the breadcrumb, true when clicked.
    private static bool Crumb(string icon, string text, string tooltip, bool current)
    {
        if (text.Length > CrumbLength)
            text = text[..(CrumbLength - 1)] + "…";
        string label = $"{icon}  {text}";
        var at = ImGui.GetCursorScreenPos();
        var textSize = ImGui.CalcTextSize(label);
        bool clicked = ImGui.InvisibleButton($"##crumb_{icon}{text}", textSize);
        bool hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip(tooltip);
        }
        var color = hovered ? UiTheme.Accent : current ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] : UiTheme.TextMuted;
        ImGui.GetWindowDrawList().AddText(at, Widgets.Col(color), label);
        return clicked;
    }

    // Placing a prop with the mouse: what it is and the keys.
    private void DrawPlacementHint(Vector2 position, Vector2 size)
    {
        var placement = state.Placing;
        ImGui.SetNextWindowPos(new Vector2(position.X + size.X * 0.5f, position.Y + size.Y - Margin), ImGuiCond.Always, new Vector2(0.5f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 8f));
        if (ImGui.Begin("##placement_hint", OverlayFlags))
        {
            OverlayStyle.WindowBackground(8f, strong: true);
            if (placement.IsRow)
            {
                DrawRowHint(placement);
                ImGui.End();
                ImGui.PopStyleVar();
                return;
            }
            if (placement.Moving is not null)
            {
                string turnKey = state.Keys.Text(KeyAction.PlaceRotate) is { Length: > 0 } k ? k : "-";
                ImGui.TextColored(UiTheme.Accent, $"{Icons.MapPinned}  " + L($"Coller contre une surface : {placement.Name}"));
                ImGui.TextDisabled(L($"Clic : le poser ici · Molette ou {turnKey} : tourner (Maj + molette : 15°) · Échap : annuler"));
                if (Widgets.Button(L("Annuler##move_surface_cancel"), L("L'objet reste où il était (aussi : Échap).")))
                    state.StopPlacement();
                ImGui.End();
                ImGui.PopStyleVar();
                return;
            }
            ImGui.TextColored(UiTheme.Accent, $"{Icons.MapPinned}  " + L($"Pose : {placement.Name}"));
            if (placement.Placed.Count > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(L($"({placement.Placed.Count} posé(s))"));
            }
            string rotate = state.Keys.Text(KeyAction.PlaceRotate) is { Length: > 0 } key ? key : "-";
            ImGui.TextDisabled(L($"Clic : poser · Molette ou {rotate} : tourner (Maj + molette : 15°) · Échap : terminer"));
            if (Widgets.Button(L("Terminer##placement_end"), L("Arrête la pose et sélectionne les props posés (aussi : Échap).")))
                state.StopPlacement();
        }
        ImGui.End();
        ImGui.PopStyleVar();
    }

    // Extending a row: the module, the step, how many copies and what is left to the mouse, the slope choice.
    private void DrawRowHint(PropPlacement placement)
    {
        ImGui.TextColored(UiTheme.Accent, $"{Icons.Ruler}  " + L($"Prolonger : {placement.Name}"));
        if (placement.Placed.Count > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(L($"({placement.Placed.Count} posé(s))"));
        }
        if (placement.Row is { } row)
        {
            string axis = row.Axis == 0 ? "X" : "Y";
            string left = row.Remaining >= 0f ? L($"reste {row.Remaining:0.00} m jusqu'à la souris") : L($"dépasse la souris de {-row.Remaining:0.00} m");
            ImGui.Text(L($"{row.Modules.Count} module(s) · {row.Reach:0.00} m · pas {row.Step:0.00} m (axe {axis}) · {left}"));
            if (MathF.Abs(placement.Turn) > 0.01f)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(L($"· angle {placement.Turn:0}°"));
            }
        }
        else
            ImGui.TextDisabled(L("Montre avec la souris jusqu'où prolonger."));
        string rotate = state.Keys.Text(KeyAction.PlaceRotate) is { Length: > 0 } key ? key : "-";
        ImGui.TextDisabled(L($"Clic : poser la rangée, puis continuer depuis le dernier module · Molette ou {rotate} : tourner au raccord (Maj + molette : 15°) · Échap : terminer"));
        bool slope = placement.FollowSlope;
        if (ImGui.Checkbox(L("Suivre la pente"), ref slope))
            placement.FollowSlope = slope;
        ImGui.SetItemTooltip(L("Coché : chaque module s'incline pour rester à la même hauteur au-dessus du sol (collisions de la carte). Décoché : la rangée reste horizontale."));
        ImGui.SameLine();
        if (Widgets.Button(L("Terminer##row_end"), L("Arrête de prolonger et sélectionne les modules posés (aussi : Échap).")))
            state.StopPlacement();
    }

    // A road node test under way: what it does and its buttons, whatever is selected meanwhile.
    private void DrawPathTest(Vector2 position, Vector2 size)
    {
        var test = state.PathTest;
        ImGui.SetNextWindowPos(new Vector2(position.X + size.X * 0.5f, position.Y + size.Y - Margin), ImGuiCond.Always, new Vector2(0.5f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 8f));
        if (ImGui.Begin("##path_test", OverlayFlags))
        {
            OverlayStyle.WindowBackground(8f, strong: true);
            ImGui.TextColored(UiTheme.Accent, test.IsWalker ? $"{Icons.Footprints}  " + L("Test des nœuds : piéton") : $"{Icons.Car}  " + L("Test des nœuds : voiture"));
            string where = test.StoppedAt is { } at ? $"{at.Id.AreaId}:{at.Id.NodeId}" : "";
            string status = test.Stopped switch
            {
                PathTestDrive.Halt.DeadEnd => L($"Arrêté au nœud {where} : aucun lien ne continue (cul-de-sac, ou lien sans voie dans ce sens)."),
                PathTestDrive.Halt.OnlyBack => L($"Arrêté au nœud {where} : le seul lien repart en arrière (cul-de-sac)."),
                PathTestDrive.Halt.Unloaded => L($"Arrêté au nœud {where} : la suite est dans une zone de nœuds non chargée."),
                PathTestDrive.Halt.NodeGone => L($"Arrêté : le nœud {where} a été supprimé ou renuméroté."),
                PathTestDrive.Halt.SwitchedOff => L($"Arrêté au nœud {where} : la suite n'a que des nœuds désactivés (ruelles, parkings), que le trafic ne prend pas."),
                _ => L($"En route : {test.Passed} nœud(s) passé(s)."),
            };
            if (test.Stopped == PathTestDrive.Halt.None)
                ImGui.TextDisabled(status);
            else
                ImGui.TextColored(UiTheme.Error, status);

            if (!test.Following && Widgets.Button(L($"{Icons.Video}  Suivre##path_test"),
                    L("La caméra se place derrière la voiture ou le piéton et le suit. Bouger la caméra (touches, souris) arrête de suivre.")))
                test.Following = true;
            else if (test.Following && Widgets.Button(L($"{Icons.X}  Ne plus suivre##path_test")))
                test.Following = false;
            ImGui.SameLine();
            if (Widgets.Button(L($"{Icons.Rotate}  Recommencer##path_test"), L("Repart du nœud de départ (le chemin pris aux carrefours peut changer).")))
                test.Restart();
            if (test.StoppedAt is { } stop && state.World.PathNetwork?.GetNode(stop.Id) == stop)
            {
                ImGui.SameLine();
                if (Widgets.Button(L($"{Icons.MousePointer}  Sélectionner le nœud d'arrêt##path_test"), L("Sélectionne le nœud où le test s'est arrêté, pour voir ses liens.")))
                    state.SelectedPathNode = stop;
            }
            ImGui.SameLine();
            if (Widgets.Button(L($"{Icons.Square}  Arrêter##path_test"), L("Arrête le test : la voiture ou le piéton et son trajet disparaissent.")))
                test.Stop();
        }
        ImGui.End();
        ImGui.PopStyleVar();
    }

    // Trilogy session: while reading or after an error, a notice in the middle of the view.
    private void DrawClassicNotice(Vector2 position, Vector2 size)
    {
        if (state.Other is not { } classic || (classic.Library is not null && classic.Error is null))
            return;
        ImGui.SetNextWindowPos(position + size * 0.5f, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(0f, 0f), new Vector2(Math.Min(460f, size.X - 2f * Margin), float.MaxValue));
        if (ImGui.Begin("##classic_notice", OverlayFlags | ImGuiWindowFlags.NoInputs))
        {
            ImGui.PushTextWrapPos(Math.Min(440f, size.X - 4f * Margin));
            ImGui.TextColored(UiTheme.Accent, $"{Icons.MapPinned}  {classic.GameName}");
            if (classic.Error is { } error)
                ImGui.TextColored(UiTheme.Error, L($"Lecture impossible : {error}"));
            else if (classic.Folder is null)
                ImGui.TextUnformatted(L("Jeu introuvable."));
            else
                ImGui.TextUnformatted(classic.Status);
            ImGui.PopTextWrapPos();
        }
        ImGui.End();
    }

    // GTA IV session: while reading, a notice in the middle; once the map is shown as boxes, a short line at the bottom.
    private void DrawGta4Notice(Vector2 position, Vector2 size)
    {
        var gta4 = state.Gta4;
        bool mapShown = gta4.IsLoaded && gta4.MapBoxes is { Count: > 0 };
        if (mapShown)
            ImGui.SetNextWindowPos(new Vector2(position.X + size.X * 0.5f, position.Y + size.Y - Margin), ImGuiCond.Always, new Vector2(0.5f, 1f));
        else
            ImGui.SetNextWindowPos(position + size * 0.5f, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(0f, 0f), new Vector2(Math.Min(460f, size.X - 2f * Margin), float.MaxValue));
        if (ImGui.Begin("##gta4_notice", OverlayFlags | ImGuiWindowFlags.NoInputs))
        {
            ImGui.PushTextWrapPos(Math.Min(440f, size.X - 4f * Margin));
            if (mapShown)
            {
                bool modelsShown = state.IsLayerVisible(ModelLayer.LayerName);
                ImGui.TextColored(UiTheme.Accent, $"{Icons.MapPinned}  " + L($"Liberty City : {Widgets.Count(gta4.MapBoxes!.Count)} objets"));
                ImGui.TextDisabled(modelsShown
                    ? L("Clic sur un objet pour voir ses propriétés (lecture seule).")
                    : L("Affiche « Carte en 3D » dans le panneau Calques pour voir la carte."));
            }
            else
            {
                ImGui.TextColored(UiTheme.Accent, $"{Icons.MapPinned}  GTA IV");
                if (gta4.IsBusy)
                    ImGui.TextUnformatted(L("Ouverture des archives de GTA IV..."));
                else if (gta4.Error is { } error)
                    ImGui.TextColored(UiTheme.Error, L($"Lecture de GTA IV impossible : {error}"));
                else
                    ImGui.TextUnformatted(L($"{Widgets.Count(gta4.Files.EnumerateArchives().Count())} archives ouvertes, {Widgets.Count(gta4.Files.AllFiles.Count)} fichiers."));
                ImGui.TextDisabled(L("La carte 3D de GTA IV arrive dans une prochaine version. En attendant, ses archives se parcourent dans l'explorateur d'archives (F3)."));
            }
            ImGui.PopTextWrapPos();
        }
        ImGui.End();
    }

    // Move, turn, scale, collisions and their steps: only where the map can be changed.
    private void DrawEditingTools()
    {
        var settings = state.Settings;
        string moveStep = SettingsWindow.StepText(settings.SnapMove, "{0} m"), turnStep = SettingsWindow.StepText(settings.SnapRotate, "{0}°"),
            scaleStep = SettingsWindow.StepText(settings.SnapScale, "{0}");
        ToolButton("##tool_move", Icons.Move, TransformTool.Move,
            L($"Déplacer (2) : flèches le long d'un axe, carrés dans un plan\nCtrl : par pas de {moveStep} · Maj : coller à un coin d'un objet · Échap : annuler"));
        ImGui.SameLine();
        ToolButton("##tool_rotate", Icons.Rotate, TransformTool.Rotate,
            L($"Tourner (3) : anneaux autour de X, Y et Z\nCtrl : par pas de {turnStep} · Échap : annuler"));
        ImGui.SameLine();
        ToolButton("##tool_scale", Icons.Scale, TransformTool.Scale,
            L($"Mettre à l'échelle (4) : X ou Y = horizontale, Z = verticale, centre = les deux\nCtrl : par pas de {scaleStep} · Échap : annuler"));
        ImGui.SameLine();
        ToolButton("##tool_collision", Icons.Mountain, TransformTool.Collision,
            L("Collisions (5) : clic sur une surface de collision, Ctrl+clic pour en ajouter ou en retirer,\n")
            + L("glisser = toutes les surfaces visibles dans le rectangle (Ctrl : ajouter)\nSuppr : supprimer · matériau : panneau Propriétés"));
        ImGui.SameLine();
        ToolButton("##tool_navmesh", Icons.PersonStanding, TransformTool.NavMesh,
            L("Navmesh (6) : clic sur un polygone du navmesh (là où marchent les PNJ), Ctrl+clic pour en ajouter ou en retirer,\n")
            + L("glisser = tous les polygones visibles dans le rectangle\noptions (trottoir, route, eau...) : panneau Propriétés")
            + L("\nflèches : déplacer les polygones choisis, clic sur un coin : le déplacer seul"));
        if (!state.IsOtherGame)
        {
            ImGui.SameLine();
            ToolButton("##tool_grass", Icons.TreePine, TransformTool.Grass,
                L("Herbe (7) : clic gauche maintenu sur le sol pour peindre ou effacer de l'herbe\nmodèle, rayon, densité : panneau Propriétés"));
        }
        if (state.CanEditWater)
        {
            ImGui.SameLine();
            ToolButton("##tool_water", Icons.Waves, TransformTool.Water,
                L("Eau (8) : clic sur une surface d'eau (ou une zone de calme / de vagues) pour la choisir\n")
                + L("poignées : déplacer, monter / descendre, tirer les bords\nvaleurs et options : panneau Propriétés"));
        }

        OverlayStyle.Divider();
        bool followGround = state.Settings.FollowGround;
        if (OverlayStyle.IconButton("##follow_ground", Icons.Footprints,
            L("Suivre le sol : en déplaçant avec les flèches X / Y ou le carré au sol, l'objet reste posé sur la collision"), active: followGround))
        {
            state.Settings.FollowGround = !followGround;
            state.SaveSettings();
        }
        ImGui.SameLine();
        DrawGridButton();
        ImGui.SameLine();
        // The step of the tool in use (Ctrl held while dragging a handle).
        string shownStep = state.Tool switch { TransformTool.Rotate => turnStep, TransformTool.Scale => scaleStep, _ => moveStep };
        if (OverlayStyle.MenuButton("##snap_steps", Icons.Ruler, shownStep, L("Crans : pas des poignées quand on maintient Ctrl")))
            ImGui.OpenPopup("snap_menu");
        var snapAnchor = new Vector2(ImGui.GetItemRectMin().X, ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y);
        if (OverlayStyle.BeginPopup("snap_menu", snapAnchor))
        {
            DrawSnapMenu();
            OverlayStyle.EndPopup();
        }
    }

    private void DrawGridButton()
    {
        bool grid = state.Settings.ShowGrid;
        if (OverlayStyle.IconButton("##grid", Icons.Grid, L("Grille au sol"), active: grid))
        {
            state.Settings.ShowGrid = !grid;
            state.SaveSettings();
        }
    }

    private void DrawBar()
    {
        ToolButton("##tool_select", Icons.MousePointer, TransformTool.Select, L("Sélection (1) : clic gauche sur un objet"));
        ImGui.SameLine();
        if (state.Features.Editing)
            DrawEditingTools();
        else
            DrawGridButton();

        OverlayStyle.Divider();
        if (OverlayStyle.MenuButton("##layers", Icons.Layers, L("Calques"), L("Afficher ou masquer les familles de calques")))
            ImGui.OpenPopup("layers_menu");
        var layersAnchor = new Vector2(ImGui.GetItemRectMin().X, ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y);
        ImGui.SameLine();
        if (OverlayStyle.MenuButton("##camera", Icons.Video, $"{cameraController.Speed:0} m/s", L("Caméra : vitesse, champ de vision, commandes")))
            ImGui.OpenPopup("camera_menu");
        var cameraAnchor = new Vector2(ImGui.GetItemRectMin().X, ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y);
        ImGui.SameLine();
        float hour = state.TimeOfDay;
        if (OverlayStyle.MenuButton("##time", IsNight(hour) ? Icons.Moon : Icons.Sun, FormatHour(hour), L("Heure du jour : soleil, lumière et ciel")))
            ImGui.OpenPopup("time_menu");
        var timeAnchor = new Vector2(ImGui.GetItemRectMin().X, ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y);

        if (OverlayStyle.BeginPopup("time_menu", timeAnchor))
        {
            DrawTimeMenu();
            OverlayStyle.EndPopup();
        }
        if (OverlayStyle.BeginPopup("layers_menu", layersAnchor))
        {
            DrawLayersMenu();
            OverlayStyle.EndPopup();
        }
        if (OverlayStyle.BeginPopup("camera_menu", cameraAnchor))
        {
            DrawCameraMenu();
            OverlayStyle.EndPopup();
        }
    }

    // Steps of the handles with Ctrl, as in Settings > Edition.
    private void DrawSnapMenu()
    {
        var settings = state.Settings;
        ImGui.TextDisabled(L("Crans (Ctrl en glissant une poignée)"));
        settings.SnapMove = StepRow(L("Déplacer"), "snap_move", settings.SnapMove, SettingsWindow.MoveSteps, "{0} m");
        settings.SnapRotate = StepRow(L("Tourner"), "snap_rotate", settings.SnapRotate, SettingsWindow.RotateSteps, "{0}°");
        settings.SnapScale = StepRow(L("Échelle"), "snap_scale", settings.SnapScale, SettingsWindow.ScaleSteps, "{0}");
    }

    private float StepRow(string label, string id, float value, float[] steps, string format)
    {
        ImGui.SeparatorText(label);
        for (int i = 0; i < steps.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();
            bool current = MathF.Abs(steps[i] - value) < 1e-4f;
            if (current)
                ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.Accent);
            if (ImGui.Selectable($"{SettingsWindow.StepText(steps[i], format)}##{id}_{i}", current, ImGuiSelectableFlags.NoAutoClosePopups,
                    new Vector2(ImGui.CalcTextSize(SettingsWindow.StepText(steps[i], format)).X, 0)))
            {
                value = steps[i];
                state.SaveSettings();
            }
            if (current)
                ImGui.PopStyleColor();
        }
        return value;
    }

    private void ToolButton(string id, string icon, TransformTool tool, string tooltip)
    {
        if (OverlayStyle.IconButton(id, icon, tooltip, active: state.Tool == tool))
            state.Tool = tool;
    }

    private void DrawLayersMenu()
    {
        foreach (var (label, icon, layers) in LayerGroups)
        {
            bool any = layers.Any(state.IsLayerVisible);
            if (ImGui.MenuItem($"{icon}  {label}", null, any))
                foreach (var layer in layers)
                    state.SetLayerVisible(layer, !any);
        }
        ImGui.Separator();
        bool grid = state.Settings.ShowGrid;
        if (ImGui.MenuItem(L($"{Icons.Grid}  Grille au sol"), null, grid))
        {
            state.Settings.ShowGrid = !grid;
            state.SaveSettings();
        }
        ImGui.TextDisabled(L("Détail par catégorie : panneau Calques."));
    }

    private static bool IsNight(float hour) => hour < 6f || hour >= 20f;

    private static string FormatHour(float hour)
    {
        int minutes = (int)MathF.Round(hour * 60f) % (24 * 60);
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    private void DrawTimeMenu()
    {
        var settings = state.Settings;
        float hour = state.TimeOfDay;
        ImGui.SetNextItemWidth(220);
        if (ImGui.SliderFloat("##hour", ref hour, 0f, 24f, FormatHour(hour)))
            state.TimeOfDay = hour;
        if (ImGui.IsItemDeactivatedAfterEdit())
            state.SaveSettings();

        (string Icon, string Label, float Hour)[] moments =
            [(Icons.Sunrise, L("Aube"), 6.5f), (Icons.Sun, L("Midi"), 13f), (Icons.Sunset, L("Soir"), 19f), (Icons.Moon, L("Nuit"), 23f)];
        foreach (var (icon, label, momentHour) in moments)
        {
            if (ImGui.MenuItem($"{icon}  {label}", FormatHour(momentHour), MathF.Abs(state.TimeOfDay - momentHour) < 0.01f))
            {
                state.TimeOfDay = momentHour;
                state.SaveSettings();
            }
        }

        ImGui.Separator();
        // A side menu: a drop-down list would open over this menu's own items.
        var shownWeather = WeatherChoice.Shown(settings, state.ActiveGame);
        if (OverlayStyle.BeginSubmenu($"{L("Météo")} : {WeatherChoice.Name(shownWeather)}###weather"))
        {
            foreach (var (weather, label) in WeatherChoice.For(state.ActiveGame))
            {
                if (ImGui.MenuItem(label, null, shownWeather == weather))
                {
                    settings.SetWeather(state.ActiveGame, weather);
                    state.SaveSettings();
                }
            }
            ImGui.EndMenu();
        }

        ImGui.Separator();
        bool sky = settings.ShowSky;
        if (ImGui.MenuItem(L("Ciel"), null, sky))
        {
            settings.ShowSky = !sky;
            state.SaveSettings();
        }
        bool fog = settings.Fog;
        if (ImGui.MenuItem(L("Brouillard"), null, fog))
        {
            settings.Fog = !fog;
            state.SaveSettings();
        }
        ImGui.TextDisabled(L("Autres réglages : Affichage > Paramètres d'affichage."));
    }

    private void DrawCameraMenu()
    {
        var camera = state.Camera;
        float speed = cameraController.Speed;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat(L("Vitesse (m/s)"), ref speed, CameraController.MinSpeed, CameraController.MaxSpeed, "%.0f", ImGuiSliderFlags.Logarithmic))
            cameraController.Speed = speed;
        float fov = state.Settings.FieldOfView;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat(L("Champ de vision (°)"), ref fov, MainForm.MinFieldOfView, MainForm.MaxFieldOfView, "%.0f"))
            state.Settings.FieldOfView = fov;
        if (ImGui.IsItemDeactivatedAfterEdit())
            state.SaveSettings();
        if (ImGui.MenuItem(L($"{Icons.House}  Revenir à l'origine")))
        {
            camera.Position = new Vector3(-150f, -150f, 100f);
            camera.LookAt(Vector3.Zero);
        }
        if (state.Selection is { } entity && ImGui.MenuItem(L($"{Icons.Crosshair}  Aller à l'objet sélectionné")))
            state.FocusOn(entity);

        ImGui.Separator();
        ImGui.TextDisabled(L("Clic droit maintenu + souris : regarder autour"));
        ImGui.TextDisabled(L("Z Q S D / W A S D / flèches : se déplacer"));
        ImGui.TextDisabled(L("Espace ou E : monter      C : descendre"));
        ImGui.TextDisabled(L("Shift : 5 fois plus rapide      Molette : vitesse"));
        ImGui.TextDisabled(L("Clic gauche : sélectionner      Échap : désélectionner"));
        ImGui.TextDisabled(L("1 / 2 / 3 / 4 : sélection, déplacer, tourner, échelle"));
        ImGui.TextDisabled(L("Ctrl en glissant : par pas      Suppr : supprimer"));
        ImGui.TextDisabled(L("Fin : poser les objets sélectionnés au sol"));
        ImGui.TextDisabled(L("Ctrl+C / Ctrl+V : copier, coller au centre de la vue"));
        ImGui.TextDisabled(L("Bouton empreintes : suivre le sol en déplaçant"));
    }

    // The three world axes as the camera sees them: thin lines with a colored letter at the tip, no background.
    private void DrawAxes()
    {
        float diameter = AxesRadius * 2f;
        ImGui.Dummy(new Vector2(diameter, diameter));
        var center = ImGui.GetItemRectMin() + new Vector2(AxesRadius);
        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRectFullScreen();

        uint shadow = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f));
        var view = state.Camera.View;
        var projected = Axes
            .Select(a => (Axis: a, Direction: Vector3.TransformNormal(a.Direction, view)))
            .OrderBy(p => p.Direction.Z); // View space looks down -Z: the most negative Z is the farthest.
        foreach (var (axis, direction) in projected)
        {
            var offset = new Vector2(direction.X, -direction.Y);
            var end = center + offset * (AxesRadius - 10f);
            bool behind = direction.Z < -0.2f;
            uint color = ImGui.GetColorU32(axis.Color with { W = behind ? 0.7f : 1f });
            drawList.AddLine(center, end, shadow, 4f);
            drawList.AddLine(center, end, color, 2f);

            ImGui.PushFont(UiTheme.SemiboldFont);
            // Letter just past the tip of its line (in the line's direction, centered when it points at the camera).
            var textSize = ImGui.CalcTextSize(axis.Label);
            float length = offset.Length();
            var direction2D = length > 1e-3f ? offset / length : Vector2.Zero;
            var textPos = Widgets.Snap(end + direction2D * (textSize.X * 0.5f + 3f) - textSize * 0.5f);
            drawList.AddText(textPos + new Vector2(1f, 1f), shadow, axis.Label);
            drawList.AddText(textPos, color, axis.Label);
            ImGui.PopFont();
        }
        drawList.AddCircleFilled(center, 2f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.7f)));
        drawList.PopClipRect();
    }
}
