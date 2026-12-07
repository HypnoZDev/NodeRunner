using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Installation;

namespace NodeRunner.App.Ui;

// Bar at the bottom of the window. Left: what is going on (loading, messages, unsaved changes), then what the mouse and
// the keys do right now (for the tool in use, the keys held). Right: errors, camera position, game edition and frames
// per second. The project, the map version and the DLC are in the toolbar.
internal sealed class StatusBar(AppState state, Action openErrors)
{
    private const float PaddingY = 3f;
    private const float Gap = 24f;

    // Set by the interface: a 3D handle is being dragged, the camera is looking around (right button held), and the
    // hints of the model workshop's tool.
    public Func<bool>? IsDragging { get; set; }
    public Func<bool>? IsLooking { get; set; }
    public Func<IReadOnlyList<(string Keys, string Action)>>? WorkshopHints { get; set; }
    public Func<IReadOnlyList<(string Keys, string Action)>>? PedHints { get; set; }

    public void Draw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, PaddingY));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, UiTheme.Chrome);
        if (DockLayout.BeginSideBar("##statusbar", ImGuiDir.Down, ImGui.GetTextLineHeight() + PaddingY * 2 + 2))
        {
            var right = RightTexts();
            float rightWidth = ImGui.CalcTextSize(right.Bell).X + Gap + ImGui.CalcTextSize(right.Errors).X + ImGui.CalcTextSize(right.Position).X + ImGui.CalcTextSize(right.Edition).X
                + ImGui.CalcTextSize(right.Fps).X + Gap * 3;
            float rightX = ImGui.GetWindowWidth() - ImGui.GetStyle().WindowPadding.X - rightWidth;
            bool any = DrawStatus();
            DrawHints(any, rightX - Gap);
            DrawRight(right, rightX);
        }
        ImGui.End();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(2);
    }

    // What is going on; true when something was written.
    private bool DrawStatus()
    {
        bool any = false;
        void Next()
        {
            if (any)
                Separator();
            any = true;
        }

        if (state.IsGta4)
        {
            Next();
            Item(Icons.Globe, World.Gta4World.EpisodeName(state.Gta4.Episode));
        }
        if ((state.IsClassic || state.IsRdr || state.IsManhunt2) && state.Other is { } classic)
        {
            Next();
            Item(Icons.Globe, classic.GameName);
            if (classic.Error is { } classicError)
            {
                Next();
                Item(Icons.TriangleAlert, classicError, UiTheme.Error);
            }
            else if (classic.IsBusy)
            {
                Next();
                Item(Icons.LoaderCircle, classic.Status, UiTheme.Accent with { X = 0.42f, Y = 0.70f, Z = 1f });
            }
        }
        var world = state.World;
        if (!state.IsOtherGame && world.Error is not null)
        {
            Next();
            Item(Icons.TriangleAlert, world.Status, UiTheme.Error);
            Clickable(L("Clic : voir l'erreur et copier le rapport"));
        }
        else if (!state.IsOtherGame && world.IsBusy)
        {
            Next();
            Item(Icons.LoaderCircle, world.Status, UiTheme.Accent with { X = 0.42f, Y = 0.70f, Z = 1f });
        }

        if (state.Online.Session is { IsOver: false } session)
        {
            Next();
            string host = session.Participants.Count > 0 ? session.Participants[0] : L("l'hôte");
            Item(Icons.Users, session.Role == Editor.Online.SessionRole.Host
                ? L($"Session Online : {session.Participants.Count} participant(s)")
                : L($"Session Online de {host} : c'est {host} qui enregistre"), UiTheme.Accent);
        }

        if (state.Link.IsConnected)
        {
            Next();
            Item(Icons.Monitor, L("Jeu connecté"), UiTheme.Success);
        }

        if (state.History.HasUnsavedChanges && !state.Online.IsGuest)
        {
            Next();
            Item(Icons.Save, L($"Modifications non enregistrées ({state.PendingSaveText}) : Ctrl+S"), UiTheme.Warning);
        }
        else if (state.LastSave is { } save && (DateTime.Now - save.Time).TotalSeconds < 8)
        {
            Next();
            Item(save.Success ? Icons.Check : Icons.TriangleAlert, save.Text, save.Success ? UiTheme.Success : UiTheme.Error);
        }
        return any;
    }

    // What the mouse and the keys do now, as many as fit before the right part.
    private void DrawHints(bool afterStatus, float limitX)
    {
        var hints = Hints();
        if (hints.Count == 0)
            return;
        float keyPadding = 4f;
        bool first = true;
        var drawList = ImGui.GetWindowDrawList();
        foreach (var (keys, action) in hints)
        {
            float width = ImGui.CalcTextSize(keys).X + keyPadding * 2f + 6f + ImGui.CalcTextSize(action).X;
            bool separator = first && afterStatus;
            if (separator)
                ImGui.SameLine(0, 12f);
            else if (!first)
                ImGui.SameLine(0, 16f);
            if (ImGui.GetCursorPosX() + width + (separator ? 24f : 0f) > limitX)
                return; // No room left before the right part.
            if (separator)
            {
                ImGui.TextColored(UiTheme.Rgb(0x34363C), "|");
                ImGui.SameLine(0, 12f);
            }
            first = false;
            // The key as a small cap, then what it does.
            var at = ImGui.GetCursorScreenPos();
            var size = ImGui.CalcTextSize(keys);
            drawList.AddRectFilled(at - new Vector2(0, 1), at + new Vector2(size.X + keyPadding * 2f, size.Y + 1), Widgets.Col(UiTheme.Field), 3f);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + keyPadding);
            ImGui.TextUnformatted(keys);
            ImGui.SameLine(0, keyPadding + 6f);
            ImGui.TextColored(UiTheme.TextMuted, action);
        }
    }

    private IReadOnlyList<(string Keys, string Action)> Hints()
    {
        var io = ImGui.GetIO();
        if (io.WantTextInput)
            return [(L("Entrée"), L("valider")), (L("Échap"), L("annuler la saisie"))];
        if (state.WorkshopShown && WorkshopHints?.Invoke() is { } workshop)
            return workshop;
        if (state.PedShown && PedHints?.Invoke() is { } ped)
            return ped;
        var keys = state.Keys;
        string K(Input.KeyAction action) => keys.First(action) ?? "-";
        string move = keys.MoveText();
        string escape = L("Échap");
        if (IsLooking?.Invoke() == true)
        {
            return [(move, L("se déplacer")), ($"{K(Input.KeyAction.MoveUp)} / {K(Input.KeyAction.MoveDown)}", L("monter / descendre")), (L("Maj"), L("5 fois plus vite")), (L("Molette"), L("vitesse"))];
        }
        if (IsDragging?.Invoke() == true)
            return state.Tool == TransformTool.Move && state.EditableSelection.Count > 0
                ? [("Ctrl", L("par pas")), (L("Maj"), L("coller à un coin d'un objet")), (escape, L("annuler le déplacement"))]
                : [("Ctrl", L("par pas")), (escape, L("annuler le déplacement"))];

        // Tools that take the clicks in the 3D view.
        if (state.Placing.IsActive)
        {
            string turn = L($"Molette / {K(Input.KeyAction.PlaceRotate)}");
            if (state.Placing.Moving is not null)
                return [(L("Clic"), L("le poser ici")), (turn, L("tourner")), (L("Maj+molette"), L("par 15°")), (escape, L("annuler"))];
            return state.Placing.IsRow
                ? [(L("Clic"), L("poser la rangée")), (turn, L("angle au raccord")), (L("Maj+molette"), L("par 15°")), (escape, L("terminer"))]
                : [(L("Clic"), L("poser")), (turn, L("tourner")), (L("Maj+molette"), L("par 15°")), (escape, L("terminer")), (L("Clic droit maintenu"), L("regarder autour"))];
        }
        if (state.CollisionDraw is { } drawing)
        {
            return [(L("Clic"), L($"placer un coin ({drawing.Corners.Count} / {drawing.CornerCount})")), (escape, drawing.Corners.Count > 0 ? L("effacer les coins") : L("arrêter")),
                    (L("Clic droit maintenu"), L("regarder autour"))];
        }
        if (state.OpeningTool is not null)
            return [(L("Clic sur le mur"), L("placer l'ouverture")), (escape, L("arrêter"))];
        if ((state.CutsceneOpen || state.RecordingOpen) && !state.MapCovered)
        {
            return [(L("Espace"), L("lecture / pause")), ("← / →", L("image par image")), (L("Début / Fin"), L("aller au début / à la fin")),
                    (L("Clic droit maintenu"), L("regarder autour")), (move, L("se déplacer"))];
        }

        if (io.KeyCtrl)
        {
            return state.IsOtherGame
                ? [(K(Input.KeyAction.Search), L("rechercher"))]
                : [(L("Ctrl+clic"), L("ajouter / retirer de la sélection")), ($"{K(Input.KeyAction.Undo)} / {K(Input.KeyAction.Redo)}", L("annuler / rétablir")),
                   (K(Input.KeyAction.Save), L("enregistrer")), ($"{K(Input.KeyAction.Copy)} / {K(Input.KeyAction.Paste)}", L("copier / coller")),
                   (K(Input.KeyAction.Search), L("rechercher")), (K(Input.KeyAction.Export), L("exporter"))];
        }
        if (io.KeyShift && !state.IsOtherGame)
            return [(L("Maj+clic"), L("ajouter / retirer de la sélection")), (L("Maj + déplacement"), L("caméra 5 fois plus vite"))];
        if (state.IsOtherGame)
        {
            return [(L("Clic"), L("propriétés (lecture seule)")), (L("Clic droit maintenu"), L("regarder autour")), (move, L("se déplacer")),
                    (K(Input.KeyAction.Search), L("rechercher"))];
        }
        string delete = K(Input.KeyAction.Delete);
        if (state.Tool == TransformTool.NavMesh)
        {
            if (state.SelectedNavPolygons.Count > 0)
                return [(L("Flèches / point du milieu"), L("déplacer")), (L("Clic sur un coin"), L("le déplacer seul")),
                        (L("Ctrl"), L("par crans")), (L("Échap"), L("annuler / désélectionner"))];
            return [(L("Clic"), L("choisir un polygone")), (L("Ctrl+clic"), L("ajouter / retirer")), (L("Glisser"), L("rectangle")),
                    (K(Input.KeyAction.ToolSelect), L("revenir à la sélection"))];
        }
        if (state.Tool == TransformTool.Water)
        {
            if (state.WaterDrawing)
                return [(L("Glisser"), L("dessiner le rectangle")), (L("Clic droit maintenu"), L("regarder autour")), (L("Échap"), L("arrêter d'ajouter"))];
            if (state.SelectedWater is not null)
                return [(L("Point du milieu"), L("déplacer")), (L("Flèche bleue"), L("monter / descendre")), (L("Points des bords"), L("tirer un bord")),
                        (K(Input.KeyAction.Delete), L("supprimer")), (L("Échap"), L("annuler / désélectionner"))];
            return [(L("Clic"), L("choisir une surface ou une zone")), (L("Panneau Propriétés"), L("surfaces, calme ou vagues")),
                    (K(Input.KeyAction.ToolSelect), L("revenir à la sélection"))];
        }
        if (state.Tool == TransformTool.Grass)
        {
            return [(L("Clic gauche maintenu"), state.GrassBrush.Erasing ? L("effacer l'herbe") : L("peindre l'herbe")),
                    (L("Clic droit maintenu"), L("regarder autour")), (K(Input.KeyAction.ToolSelect), L("revenir à la sélection"))];
        }
        if (state.Tool == TransformTool.Collision)
        {
            return [(L("Clic"), L("choisir une surface")), (L("Ctrl+clic"), L("ajouter / retirer")), (L("Glisser"), L("rectangle")),
                    (delete, L("supprimer")), (K(Input.KeyAction.ToolSelect), L("revenir à la sélection"))];
        }
        if (state.SelectedPathNodes.Count > 0)
        {
            int count = state.SelectedPathNodes.Count;
            return [(L("Tirer la poignée"), count > 1 ? L($"déplacer les {count} nœuds") : L("déplacer le nœud")), (L("Ctrl+clic"), L("ajouter / retirer un nœud")),
                    (L("Glisser"), L("rectangle de sélection")), (delete, L("supprimer")), (escape, L("désélectionner"))];
        }
        if (state.SelectedTrainNode is not null && state.CanEditTrains)
        {
            int count = state.SelectedTrainNodes.Count;
            return [(L("Tirer la poignée"), count > 1 ? L($"déplacer les {count} points") : L("déplacer le point")), (L("Ctrl+clic"), L("ajouter / retirer un point")),
                    (L("Glisser"), L("rectangle de sélection")), (delete, L("supprimer")), (escape, L("désélectionner"))];
        }
        if (state.SelectedOccluder is not null || state.SelectedCarGenerator is not null || state.SelectedScenario is not null
            || state.SelectedTimecycle is not null || state.SelectedLodLight is not null || state.SelectedRoom is not null || state.SelectedPortal is not null)
        {
            return [(L("Tirer la poignée"), L("déplacer")), (delete, L("supprimer")), (escape, L("désélectionner")), (L("Clic droit maintenu"), L("regarder autour"))];
        }
        string tools = $"{K(Input.KeyAction.ToolMove)} / {K(Input.KeyAction.ToolRotate)} / {K(Input.KeyAction.ToolScale)}";
        if (state.SelectedEntities.Count > 1)
        {
            int count = state.SelectedEntities.Count;
            return [(L("Tirer une poignée"), L($"modifier les {count} objets ensemble")), (tools, L("déplacer / tourner / échelle")), (L("Ctrl+clic"), L("ajouter / retirer")),
                    (K(Input.KeyAction.PutOnGround), L("poser au sol")), (delete, L("supprimer")), (escape, L("désélectionner"))];
        }
        if (state.Selection is not null)
        {
            return state.Tool == TransformTool.Select
                ? [(K(Input.KeyAction.PieMenu), L("menu circulaire")), (L("Double-clic"), L("modifier le modèle (porte : l'ouvrir)")), (L("Clic droit"), L("menu")), (tools, L("déplacer / tourner / échelle")),
                   (K(Input.KeyAction.PutOnGround), L("poser au sol")), (delete, L("supprimer")), (escape, L("désélectionner"))]
                : [(L("Tirer une poignée"), L("modifier")), ("Ctrl", L("par pas")), (K(Input.KeyAction.PutOnGround), L("poser au sol")), (delete, L("supprimer")),
                   (K(Input.KeyAction.ToolSelect), L("sélection")), (escape, L("désélectionner"))];
        }
        return [(L("Clic"), L("sélectionner")), (L("Glisser"), L("rectangle de sélection")), (L("Clic droit maintenu"), L("regarder autour")), (move, L("se déplacer")),
                (K(Input.KeyAction.PieMenu), L("menu circulaire")), (L("Molette"), L("vitesse")), (K(Input.KeyAction.Search), L("rechercher")),
                (K(Input.KeyAction.Shortcuts), L("raccourcis"))];
    }

    private readonly record struct RightPart(string Bell, string Errors, string Position, string Edition, string Fps, int ErrorCount);

    private RightPart RightTexts()
    {
        var p = state.Camera.Position;
        string position = $"{Icons.MapPinned}  X {p.X:0}   Y {p.Y:0}   Z {p.Z:0}";
        string edition = state.IsGta4 ? $"{Icons.HardDrive}  GTA IV" : state.IsClassic || state.IsRdr || state.IsManhunt2 ? $"{Icons.HardDrive}  {state.Other!.GameName}" : state.Game is { } game ? L($"{Icons.HardDrive}  GTA V {(game.Edition == GameEdition.Legacy ? "Legacy" : "Enhanced")}") : L($"{Icons.HardDrive}  GTA V introuvable");
        string fps = $"{Icons.Gauge}  {ImGui.GetIO().Framerate:0} FPS";
        int errorCount = Diagnostics.ErrorLog.Count;
        string errors = errorCount > 0 ? $"{Icons.TriangleAlert}  {errorCount}" : Icons.TriangleAlert;
        string bell = state.UnseenNotices > 0 ? $"{Icons.BellDot}  {state.UnseenNotices}" : Icons.Bell;
        return new RightPart(bell, errors, position, edition, fps, errorCount);
    }

    private void DrawRight(RightPart right, float x)
    {
        ImGui.SameLine();
        if (x <= ImGui.GetCursorPosX() + Gap)
            return; // Window too narrow: the left part wins.

        ImGui.SetCursorPosX(x);
        DrawBell(right.Bell);
        ImGui.SameLine(0, Gap);
        if (right.ErrorCount > 0)
            ImGui.TextColored(Diagnostics.ErrorLog.Unseen > 0 ? UiTheme.Error : UiTheme.Warning, right.Errors);
        else
            ImGui.TextDisabled(right.Errors);
        Clickable(right.ErrorCount > 0 ? L($"{right.ErrorCount} erreur(s) : clic pour les voir et copier le rapport") : L("Aucune erreur. Clic : rapport à envoyer en cas de problème"));
        ImGui.SameLine(0, Gap);
        ImGui.TextDisabled(right.Position);
        ImGui.SameLine(0, Gap);
        ImGui.TextDisabled(right.Edition);
        ImGui.SameLine(0, Gap);
        ImGui.TextUnformatted(right.Fps);
    }

    // The bell: past messages (notices, save results), newest first.
    private void DrawBell(string bell)
    {
        if (state.UnseenNotices > 0)
            ImGui.TextColored(UiTheme.Accent, bell);
        else
            ImGui.TextDisabled(bell);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip(state.UnseenNotices > 0 ? L($"{state.UnseenNotices} message(s) non lu(s) : clic pour les relire") : L("Messages récents : clic pour les relire"));
            if (ImGui.IsItemClicked())
                ImGui.OpenPopup("##notice_history");
        }
        var below = ImGui.GetItemRectMin();
        float width = ImGui.GetFontSize() * 30f;
        ImGui.SetNextWindowPos(new Vector2(MathF.Max(8f, below.X + ImGui.GetItemRectSize().X - width), below.Y - 6f), ImGuiCond.Appearing, new Vector2(0f, 1f));
        ImGui.SetNextWindowSize(new Vector2(width, 0f));
        if (!ImGui.BeginPopup("##notice_history"))
            return;
        state.MarkNoticesSeen();
        ImGui.TextUnformatted($"{Icons.Bell}  " + L("Messages"));
        var history = state.NoticeHistory;
        if (history.Count > 0)
        {
            ImGui.SameLine(width - ImGui.GetStyle().WindowPadding.X - ImGui.CalcTextSize(L("Vider")).X - ImGui.GetStyle().FramePadding.X * 2f);
            if (ImGui.SmallButton(L("Vider")))
                state.ClearNoticeHistory();
        }
        ImGui.Separator();
        if (history.Count == 0)
            ImGui.TextDisabled(L("Aucun message pour l'instant."));
        else if (ImGui.BeginChild("##notice_list", new Vector2(0f, MathF.Min(ImGui.GetFontSize() * 22f, history.Count * ImGui.GetFontSize() * 2.6f + 8f))))
        {
            ImGui.PushTextWrapPos(0f);
            for (int i = history.Count - 1; i >= 0; i--)
            {
                var notice = history[i];
                ImGui.TextColored(notice.IsWarning ? UiTheme.Warning : UiTheme.Success, notice.IsWarning ? Icons.TriangleAlert : Icons.Check);
                ImGui.SameLine();
                ImGui.TextDisabled(notice.Time.ToString("HH:mm:ss"));
                ImGui.SameLine();
                ImGui.TextUnformatted(notice.Text);
            }
            ImGui.PopTextWrapPos();
            ImGui.EndChild();
        }
        else
            ImGui.EndChild();
        ImGui.EndPopup();
    }

    private static void Item(string icon, string text, Vector4? color = null)
    {
        if (color is { } c)
            ImGui.TextColored(c, $"{icon}  {text}");
        else
            ImGui.TextUnformatted($"{icon}  {text}");
    }

    private void Clickable(string tooltip)
    {
        if (!ImGui.IsItemHovered())
            return;
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        ImGui.SetTooltip(tooltip);
        if (ImGui.IsItemClicked())
            openErrors();
    }

    private static void Separator()
    {
        ImGui.SameLine(0, 12);
        ImGui.TextColored(UiTheme.Rgb(0x34363C), "|");
        ImGui.SameLine(0, 12);
    }
}
