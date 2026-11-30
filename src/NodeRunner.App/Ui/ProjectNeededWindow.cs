using System.Numerics;
using ImGuiNET;

namespace NodeRunner.App.Ui;

// Asked when the user places a prop without a project: create or open one, then placing starts with the same prop
// (the camera does not move while the map reloads).
internal sealed class ProjectNeededWindow(AppState state, MainUi ui)
{
    private const string Title = $"{Icons.FolderPlus}  Il faut un projet###ProjetNecessaire";
    private const int RecentShown = 3;

    // The user chose to create or open a project: no question any more, waiting for it (or for a cancel).
    private bool _waiting;
    private int _idleFrames;

    public void Draw()
    {
        if (state.PlaceOnceProjectOpen is not { } hash)
        {
            _waiting = false;
            return;
        }
        if (state.Project is not null)
        {
            if (state.World is { Maps: not null, IsBusy: false, ReloadPending: false })
            {
                state.PlaceOnceProjectOpen = null;
                _waiting = false;
                state.StartPlacement(hash);
            }
            return;
        }
        if (_waiting)
        {
            // New project window closed or open dialog cancelled without a project: placing is given up.
            bool pending = ui.ProjectWindow.IsOpen || ui.ProjectWindow.Requested is not null || ui.ProjectWindow.OpenRequested is not null
                           || ui.OpenProjectRequested || ui.RecentProjectRequested is not null;
            _idleFrames = pending ? 0 : _idleFrames + 1;
            if (_idleFrames > 2)
                state.PlaceOnceProjectOpen = null;
            return;
        }
        DrawQuestion(hash);
    }

    private void DrawQuestion(uint hash)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(460f, 0f), new Vector2(460f, float.MaxValue));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16, 14));
        bool open = true;
        bool visible = ImGui.Begin(L(Title), ref open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar();
        if (visible)
        {
            string name = state.World.Names?.Describe(hash) ?? $"0x{hash:X8}";
            ImGui.TextUnformatted(L($"Poser « {name} »"));
            ImGui.Dummy(new Vector2(0, 2));
            Widgets.Hint(L("Les objets posés sont enregistrés dans un projet : un dossier qui deviendra ta ressource FiveM. ")
                         + L("Un projet par lieu (terrasse, garage, commissariat...). La pose commence dès qu'il est ouvert, au même endroit."), wrap: true);
            ImGui.Dummy(new Vector2(0, 6));
            if (Widgets.PrimaryButton(L($"{Icons.FolderPlus}  Créer un projet et poser"), 230f))
            {
                ui.ProjectWindow.Open();
                Wait();
            }
            ImGui.SameLine();
            if (Widgets.Button(L($"{Icons.FolderOpen}  Ouvrir un projet..."), width: 180f))
            {
                ui.OpenProjectRequested = true;
                Wait();
            }
            var recent = state.Settings.RecentProjects.Where(NodeRunner.Editor.MapProject.Exists).Take(RecentShown).ToList();
            if (recent.Count > 0)
            {
                ImGui.Dummy(new Vector2(0, 4));
                ImGui.SeparatorText(L("Projets récents"));
                foreach (string folder in recent)
                {
                    if (ImGui.Selectable($"{Icons.FolderOpen}  {Path.GetFileName(folder)}##needed_{folder}"))
                    {
                        ui.RecentProjectRequested = folder;
                        Wait();
                    }
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                        ImGui.SetTooltip(folder);
                }
            }
            ImGui.Dummy(new Vector2(0, 4));
            if (Widgets.Button(L("Annuler"), width: 90f) || ImGui.IsKeyPressed(ImGuiKey.Escape))
                open = false;
        }
        ImGui.End();
        if (!open)
            state.PlaceOnceProjectOpen = null;
    }

    private void Wait()
    {
        _waiting = true;
        _idleFrames = 0;
    }
}
