using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// Taking the changes of another resource or project that ships the same map file: what comes in by itself, then each
// object both sides changed differently, to settle one by one (keep ours, take theirs, back to the game's) before
// everything is applied in one undo step.
internal sealed class MergeConflictsWindow(AppState state)
{
    public const string Title = $"{Icons.GitBranch}  Conflits entre ressources###MergeConflicts";
    private const float Width = 720f;

    private bool _open;
    private PendingMerge? _merge;
    private Action<(string Text, bool Success, List<string> Conflicts)>? _done;

    // The conflict shown in the 3D view.
    private MergeConflict? _current;

    public bool IsOpen => _open && _merge is not null;

    public void Open(PendingMerge merge, Action<(string Text, bool Success, List<string> Conflicts)> done)
    {
        _merge = merge;
        _done = done;
        _open = true;
        if (merge.Choosable.FirstOrDefault() is { } first)
            GoTo(first);
    }

    private void Close()
    {
        _open = false;
        _merge = null;
        _current = null;
        state.ShowMergeConflict(null);
    }

    public static string ChoiceText(MergeChoice choice) => choice switch
    {
        MergeChoice.Theirs => L("Prendre la leur"),
        MergeChoice.Game => L("Remettre comme le jeu"),
        _ => L("Garder la mienne"),
    };

    public void Draw()
    {
        if (!_open || _merge is not { } merge)
            return;
        // Beside the 3D view's right edge: the versions stay in sight.
        var (scenePosition, sceneSize) = DockLayout.SceneArea;
        ImGui.SetNextWindowPos(new Vector2(scenePosition.X + sceneSize.X - 16f, scenePosition.Y + 60f), ImGuiCond.Appearing, new Vector2(1f, 0f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(Width, 0f), new Vector2(Width, float.MaxValue));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16, 14));
        bool visible = ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar();
        if (visible)
        {
            DrawContent(merge);
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsKeyPressed(ImGuiKey.Escape))
                _open = false;
        }
        ImGui.End();
        if (!_open && _merge is not null)
            Close();
    }

    private void DrawContent(PendingMerge merge)
    {
        var plan = merge.Plan;
        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextUnformatted(L($"« {merge.Owner} » change aussi {merge.FileName}"));
        ImGui.PopFont();
        Widgets.Hint(L("FiveM ne charge qu'un fichier par nom : les deux versions doivent être réunies dans la tienne. ")
            + L("Ce qu'une seule version change est repris tel quel ; un objet changé des deux côtés attend ton choix."), wrap: true);
        ImGui.Spacing();

        var parts = new List<string>();
        if (plan.Moves.Count > 0)
            parts.Add(L($"{plan.Moves.Count} déplacé(s)"));
        if (plan.Deletions.Count > 0)
            parts.Add(L($"{plan.Deletions.Count} supprimé(s)"));
        if (plan.Additions.Count > 0)
            parts.Add(L($"{plan.Additions.Count} ajouté(s) au YMAP du projet"));
        ImGui.TextColored(UiTheme.Success, parts.Count == 0 ? L("Rien à reprendre sans conflit.") : L($"Repris sans conflit : {string.Join(", ", parts)}."));
        ImGui.Spacing();

        var conflicts = plan.Conflicts;
        ImGui.TextUnformatted(L($"{conflicts.Count} conflit(s)"));
        ImGui.SameLine();
        if (Widgets.Button(L("Tout : garder la mienne##mc_all_ours")))
            SetAll(conflicts, MergeChoice.Ours);
        ImGui.SameLine();
        if (Widgets.Button(L("Tout : prendre la leur##mc_all_theirs")))
            SetAll(conflicts, MergeChoice.Theirs);

        var choosable = conflicts.Where(c => c.CanChoose).ToList();
        int at = _current is null ? -1 : choosable.IndexOf(_current);
        if (choosable.Count > 0)
        {
            ImGui.BeginDisabled(at <= 0);
            if (Widgets.Button($"{Icons.ChevronLeft}##mc_prev", L("Conflit précédent")))
                GoTo(choosable[at - 1]);
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(at >= choosable.Count - 1);
            if (Widgets.Button($"{Icons.ChevronRight}##mc_next", L("Conflit suivant")))
                GoTo(choosable[at + 1]);
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(at >= 0 ? L($"Dans la vue 3D : {at + 1} / {choosable.Count}") : L("Clique sur la cible d'un objet pour le voir dans la vue 3D."));
            Widgets.Hint(L("Gris : jeu d'origine · bleu : ta version · orange : leur version. Clique sur une étiquette dans la vue 3D pour choisir."), wrap: true);
        }

        if (ImGui.BeginTable("##mc_list", 4, ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV,
                new Vector2(0f, Math.Min(340f, (conflicts.Count + 1) * ImGui.GetFrameHeightWithSpacing() + 4f))))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(L("Objet"), ImGuiTableColumnFlags.WidthStretch, 0.4f);
            ImGui.TableSetupColumn(L("Ce qui diffère"), ImGuiTableColumnFlags.WidthStretch, 0.6f);
            ImGui.TableSetupColumn(L("Choix"), ImGuiTableColumnFlags.WidthFixed, 180f);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30f);
            ImGui.TableHeadersRow();
            var names = state.World.Names;
            for (int i = 0; i < conflicts.Count; i++)
            {
                var conflict = conflicts[i];
                ImGui.TableNextRow();
                if (conflict == _current)
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, Widgets.Col(UiTheme.Accent with { W = 0.22f }));
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(names?.Describe(conflict.ArchetypeHash) ?? $"0x{conflict.ArchetypeHash:X8}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Widgets.Fit(conflict.Reason, ImGui.GetContentRegionAvail().X));
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                    ImGui.SetTooltip(conflict.Reason);
                ImGui.TableNextColumn();
                if (conflict.CanChoose)
                {
                    ImGui.SetNextItemWidth(-1f);
                    if (ImGui.BeginCombo($"##mc_choice{i}", ChoiceText(conflict.Choice)))
                    {
                        foreach (var choice in new[] { MergeChoice.Ours, MergeChoice.Theirs, MergeChoice.Game })
                        {
                            if (ImGui.Selectable(ChoiceText(choice), conflict.Choice == choice))
                                conflict.Choice = choice;
                        }
                        ImGui.EndCombo();
                    }
                }
                else
                {
                    ImGui.TextDisabled(L("ta version est gardée"));
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                        ImGui.SetTooltip(L("Plusieurs objets de ce modèle ont changé tout près les uns des autres : impossible de savoir ")
                            + L("lequel est lequel avec certitude. Règle-le à la main si besoin."));
                }
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"{Icons.Crosshair}##mc_go{i}"))
                    GoTo(conflict);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                    ImGui.SetTooltip(L("Aller à l'objet"));
            }
            ImGui.EndTable();
        }
        ImGui.Spacing();

        if (Widgets.PrimaryButton(L($"{Icons.ArrowDownToLine}  Reprendre les changements##mc_apply")))
        {
            var result = state.ApplyMerge(merge);
            _done?.Invoke(result);
            Close();
        }
        ImGui.SameLine();
        if (Widgets.Button(L("Annuler##mc_cancel")))
            Close();
        Widgets.Hint(L("Tout est fait en une seule étape d'annulation (Ctrl+Z)."), wrap: true);
    }

    private static void SetAll(IEnumerable<MergeConflict> conflicts, MergeChoice choice)
    {
        foreach (var conflict in conflicts.Where(c => c.CanChoose))
            conflict.Choice = choice;
    }

    private void GoTo(MergeConflict conflict)
    {
        state.ShowMergeConflict(conflict);
        if (conflict.CanChoose)
            _current = conflict;
        if (conflict.Ours is { IsDeleted: false } entity)
            state.Select(entity);
        if (state.MergeGhosts.Shown == conflict && state.MergeGhosts.Frame() is { } frame)
            state.FocusOn(frame.Center, frame.Radius);
        else if (conflict.Ours is { IsDeleted: false } shown)
            state.FocusOn(shown);
        else
            state.FocusOn(conflict.Ours?.Position ?? conflict.Position, 15f);
    }
}
