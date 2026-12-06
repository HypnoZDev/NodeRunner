using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Hashing;

namespace NodeRunner.App.Ui;

// Properties panel while the grass tool is on: the brush (paint or erase, model, radius, density, size, colour).
internal sealed class GrassProperties(AppState state, GrassLayer layer)
{
    public void Draw()
    {
        var brush = state.GrassBrush;
        var edits = state.GrassEdits;
        if (Widgets.Section(L("Pinceau d'herbe"), "grass_brush"))
        {
            int mode = brush.Erasing ? 1 : 0;
            if (Widgets.Segmented("##grass_mode", [L("Peindre"), L("Effacer")], ref mode))
                brush.Erasing = mode == 1;
            ImGui.Dummy(new Vector2(0, 2));

            if (Widgets.BeginProperties("##grass_brush"))
            {
                var names = state.World.Names ?? new HashNames();
                var kinds = layer.Kinds.Select(k => (k.Key, k.Value.Count))
                    .Concat(edits.Kinds.Keys.Where(k => !layer.Kinds.ContainsKey(k)).Select(k => (Key: k, Count: 0L)))
                    .OrderByDescending(k => k.Item2).ToList();
                if (brush.Archetype == 0 && kinds.Count > 0)
                    brush.Archetype = kinds[0].Key;
                if (!brush.Erasing)
                {
                    Widgets.Property(L("Modèle"), L("Les modèles d'herbe chargés autour de la caméra (les plus fréquents en premier)."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    string current = brush.Archetype == 0 ? L("aucun autour") : names.Describe(brush.Archetype);
                    if (ImGui.BeginCombo("##grass_model", current))
                    {
                        foreach (var (hash, count) in kinds)
                        {
                            string label = count > 0 ? $"{names.Describe(hash)}  ({Widgets.Count(count)})" : names.Describe(hash);
                            if (ImGui.Selectable($"{label}##{hash}", hash == brush.Archetype))
                                brush.Archetype = hash;
                        }
                        ImGui.EndCombo();
                    }
                }

                Widgets.Property(L("Rayon"));
                ImGui.SetNextItemWidth(-float.Epsilon);
                float radius = brush.Radius;
                if (ImGui.SliderFloat("##grass_radius", ref radius, 0.5f, 25f, "%.1f m", ImGuiSliderFlags.Logarithmic))
                    brush.Radius = radius;

                if (!brush.Erasing)
                {
                    Widgets.Property(L("Densité"), L("Touffes par mètre carré : le pinceau complète jusqu'à cette densité, sans doubler l'herbe déjà là."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    float density = brush.Density;
                    if (ImGui.SliderFloat("##grass_density", ref density, 0.1f, 10f, L("%.1f / m²"), ImGuiSliderFlags.Logarithmic))
                        brush.Density = density;

                    Widgets.Property(L("Taille"), L("Taille des touffes, entre la plus petite et la plus grande de leur modèle."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    float min = brush.MinSize * 100f, max = brush.MaxSize * 100f;
                    if (ImGui.DragFloatRange2("##grass_size", ref min, ref max, 0.5f, 0f, 100f, "%.0f %%", "%.0f %%", ImGuiSliderFlags.AlwaysClamp))
                    {
                        brush.MinSize = min / 100f;
                        brush.MaxSize = Math.Max(min, max) / 100f;
                    }

                    Widgets.Property(L("Couleur"), L("Teinte que les touffes prennent du sol. Automatique : celle de l'herbe du même modèle autour."));
                    bool auto = brush.Color is null;
                    if (ImGui.Checkbox(L("Automatique") + "##grass_auto", ref auto))
                        brush.Color = auto ? null : layer.Kinds.GetValueOrDefault(brush.Archetype).Color is var c && c != Vector3.Zero ? c : new Vector3(0.35f, 0.45f, 0.2f);
                    if (brush.Color is { } color)
                    {
                        ImGui.SameLine();
                        if (ImGui.ColorEdit3("##grass_color", ref color, ImGuiColorEditFlags.NoInputs))
                            brush.Color = color;
                    }
                }
                Widgets.EndProperties();
            }
            Widgets.Hint(brush.Erasing
                ? L("Clic gauche maintenu sur le sol : efface l'herbe sous le pinceau (celle du jeu comme celle peinte).")
                : L("Clic gauche maintenu sur le sol : peint des touffes du modèle choisi. Un coup de pinceau = une étape d'annulation."), wrap: true);
        }

        if (!state.IsLayerVisible(GrassLayer.LayerName))
        {
            Widgets.Hint(L("Le calque Herbe est masqué : l'herbe ne se voit pas."), wrap: true);
            if (Widgets.Button(L("Afficher l'herbe")))
                state.SetLayerVisible(GrassLayer.LayerName, true);
        }

        if (Widgets.Section(L("Herbe du projet"), "grass_project"))
        {
            if (Widgets.BeginProperties("##grass_project"))
            {
                int files = edits.Files.Count;
                long added = edits.Files.Sum(f => (long)edits.AddedIn(f).Count()), removed = edits.Files.Sum(f => (long)edits.RemovedCount(f));
                Widgets.PropertyText(L("Fichiers d'herbe"), files == 0 ? L("aucun changement") : $"{files} .ymap");
                Widgets.PropertyText(L("Touffes peintes"), Widgets.Count(added));
                Widgets.PropertyText(L("Touffes du jeu effacées"), Widgets.Count(removed));
                Widgets.EndProperties();
            }
            Widgets.Hint(L("L'herbe est écrite dans les YMAP d'herbe du projet au Ctrl+S et ajoutée à la ressource à l'export FiveM. ")
                + L("Là où le jeu n'a pas d'herbe, elle va dans un fichier d'herbe à part du projet."), wrap: true);
        }
    }
}
