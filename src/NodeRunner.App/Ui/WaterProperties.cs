using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Water;

namespace NodeRunner.App.Ui;

// Properties panel while the water tool is on: what a click picks, then the values of the chosen surface or zone
// (sides, height, shape, options; calm; waves), each change one undo step.
internal sealed class WaterProperties(AppState state)
{
    private WaterArea _editStart;

    private static readonly WaterQuadShape[] Shapes =
        [WaterQuadShape.Rectangle, WaterQuadShape.WithoutNorthEast, WaterQuadShape.WithoutSouthEast, WaterQuadShape.WithoutSouthWest, WaterQuadShape.WithoutNorthWest];

    private static string ShapeName(WaterQuadShape shape) => shape switch
    {
        WaterQuadShape.WithoutNorthEast => L("Triangle (coin nord-est coupé)"),
        WaterQuadShape.WithoutSouthEast => L("Triangle (coin sud-est coupé)"),
        WaterQuadShape.WithoutSouthWest => L("Triangle (coin sud-ouest coupé)"),
        WaterQuadShape.WithoutNorthWest => L("Triangle (coin nord-ouest coupé)"),
        _ => L("Rectangle"),
    };

    public void Draw()
    {
        if (!state.CanEditWater)
        {
            Widgets.Hint(L("L'eau se modifie seulement dans GTA V."), wrap: true);
            return;
        }
        if (Widgets.Section(L("Outil Eau"), "water_tool"))
        {
            int kind = (int)state.WaterPickKind;
            if (Widgets.Segmented("##water_kind", [L("Surfaces"), L("Calme"), L("Vagues")], ref kind,
                [L("Les surfaces d'eau : mer près des côtes, lacs, rivières, ports."),
                 L("Zones de calme : les vagues y sont plus petites (ports, marinas)."),
                 L("Zones de vagues : la houle y arrive vers la côte.")]))
            {
                state.WaterPickKind = (WaterKind)kind;
                state.SelectedWater = null;
            }
            Widgets.Hint(L("Clic sur la vue 3D pour en choisir une. Les contours jaunes sont celles déjà modifiées dans le projet."), wrap: true);
            string add = state.WaterPickKind switch
            {
                WaterKind.Calm => L("Ajouter une zone de calme"),
                WaterKind.Waves => L("Ajouter une zone de vagues"),
                _ => L("Ajouter une surface"),
            };
            if (Widgets.Button(state.WaterDrawing ? $"{Icons.X}  {L("Arrêter d'ajouter")}" : $"{Icons.Plus}  {add}"))
                state.WaterDrawing = !state.WaterDrawing;
            if (state.WaterDrawing)
                Widgets.Hint(L("Glisser dans la vue 3D pour dessiner le rectangle, posé à la hauteur de l'eau sous la souris (la mer sinon) : ")
                    + L("la flèche bleue la règle ensuite. Échap pour arrêter."), wrap: true);
        }

        if (state.SelectedWater is { } item && state.WaterAreaOf(item) is { } area)
            DrawArea(item, area);

        if (!state.IsLayerVisible(World.WaterLayer.LayerName))
        {
            Widgets.Hint(L("Le calque Eau est masqué : l'eau ne se voit pas."), wrap: true);
            if (Widgets.Button(L("Afficher l'eau")))
                state.SetLayerVisible(World.WaterLayer.LayerName, true);
        }

        if (Widgets.Section(L("Eau du projet"), "water_project"))
        {
            if (Widgets.BeginProperties("##water_project"))
            {
                var edits = state.WaterEdits;
                var changed = edits.Changed.Keys.Where(c => !WaterEdits.IsAdded(c)).ToList();
                var added = edits.Changed.Keys.Where(WaterEdits.IsAdded).ToList();
                string Counts(WaterKind kind) => L($"{changed.Count(c => c.Kind == kind)} modifiée(s), {added.Count(c => c.Kind == kind)} ajoutée(s), {edits.Deleted.Count(c => c.Kind == kind)} supprimée(s)");
                Widgets.PropertyText(L("Surfaces"), Counts(WaterKind.Surface));
                Widgets.PropertyText(L("Zones de calme"), Counts(WaterKind.Calm));
                Widgets.PropertyText(L("Zones de vagues"), Counts(WaterKind.Waves));
                Widgets.EndProperties();
            }
            Widgets.Hint(L("Les changements de l'eau sont gardés dans le projet (eau.json) au Ctrl+S. L'export FiveM ajoute à la ressource ")
                + L("un water.xml complet (Los Santos et Cayo Perico) et le petit script qui le charge."), wrap: true);
        }
    }

    private void DrawArea(WaterRef item, WaterArea area)
    {
        string title = item.Kind switch
        {
            WaterKind.Calm => L("Zone de calme"),
            WaterKind.Waves => L("Zone de vagues"),
            _ => L("Surface d'eau"),
        };
        if (!Widgets.Section(title, "water_area"))
            return;
        if (Widgets.BeginProperties("##water_area"))
        {
            if (WaterEdits.IsAdded(item))
                Widgets.PropertyText(L("Fichier"), L("ajoutée par le projet"));
            else
                Widgets.PropertyText(L("Fichier"), $"{Path.GetFileName(WaterMap.WaterFiles[item.File])}, n° {item.Index}",
                    item.File == 1 ? L("L'eau de Cayo Perico.") : L("L'eau de Los Santos et Blaine County."));

            Widgets.Property(L("Ouest / Est (X)"), L("Bords en mètres. Le jeu n'accepte que des nombres pairs : ils avancent de 2 m en 2 m."));
            float width = Widgets.SplitWidth(2);
            var a = area;
            Side(item, area, ref a, "##water_minx", a.MinX, UiTheme.AxisX, width, v => a with { MinX = v }, first: true);
            Side(item, area, ref a, "##water_maxx", a.MaxX, UiTheme.AxisX, width, v => a with { MaxX = v });
            Widgets.Property(L("Sud / Nord (Y)"));
            Side(item, area, ref a, "##water_miny", a.MinY, UiTheme.AxisY, width, v => a with { MinY = v }, first: true);
            Side(item, area, ref a, "##water_maxy", a.MaxY, UiTheme.AxisY, width, v => a with { MaxY = v });
            Widgets.PropertyText(L("Taille"), L($"{a.MaxX - a.MinX:0} x {a.MaxY - a.MinY:0} m"));

            switch (item.Kind)
            {
                case WaterKind.Surface:
                    DrawSurface(item, area);
                    break;
                case WaterKind.Calm:
                    Widgets.Property(L("Vagues gardées"), L("0 % = eau plate, 100 % = vagues inchangées."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    float kept = area.Dampening * 100f;
                    if (ImGui.SliderFloat("##water_damp", ref kept, 0f, 100f, "%.0f %%", ImGuiSliderFlags.AlwaysClamp))
                        state.PreviewWater(item, area with { Dampening = MathF.Round(kept) / 100f });
                    Track(item, area, L("eau : calme"));
                    break;
                case WaterKind.Waves:
                    Widgets.Property(L("Hauteur des vagues"), L("Taille des vagues qui arrivent (environ en mètres)."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    float amplitude = area.Amplitude;
                    if (ImGui.DragFloat("##water_amp", ref amplitude, 0.05f, 0f, 10f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                        state.PreviewWater(item, area with { Amplitude = MathF.Round(amplitude * 100f) / 100f });
                    Track(item, area, L("eau : hauteur des vagues"));

                    Widgets.Property(L("Direction (°)"), L("Vers où vont les vagues : 0° = est, 90° = nord."));
                    ImGui.SetNextItemWidth(-float.Epsilon);
                    float angle = MathF.Atan2(area.Direction.Y, area.Direction.X) * 180f / MathF.PI;
                    if (ImGui.DragFloat("##water_dir", ref angle, 1f, -180f, 180f, "%.0f°", ImGuiSliderFlags.AlwaysClamp))
                    {
                        float r = angle * MathF.PI / 180f;
                        state.PreviewWater(item, area with { Direction = new Vector2(MathF.Round(MathF.Cos(r), 6), MathF.Round(MathF.Sin(r), 6)) });
                    }
                    Track(item, area, L("eau : direction des vagues"));
                    break;
            }
            Widgets.EndProperties();
        }
        if (state.IsWaterChanged(item) && !WaterEdits.IsAdded(item))
        {
            if (Widgets.Button(L("Remettre comme dans le jeu")))
                state.ResetWater(item);
            ImGui.SameLine();
        }
        if (Widgets.Button($"{Icons.Trash}  {L("Supprimer")}"))
            state.DeleteSelectedWater();
    }

    private void DrawSurface(WaterRef item, WaterArea area)
    {
        Widgets.Property(L("Hauteur (Z)"), L("Hauteur de l'eau en mètres (la mer est à 0 m, l'Alamo Sea à 30 m)."));
        ImGui.SetNextItemWidth(-float.Epsilon);
        float z = area.Z;
        if (Widgets.AxisField("##water_z", ref z, UiTheme.AxisZ, ImGui.GetContentRegionAvail().X, 0.05f, "%.2f"))
            state.PreviewWater(item, area with { Z = MathF.Round(z * 1000f) / 1000f });
        Track(item, area, L("eau : changer la hauteur"));

        Widgets.Property(L("Forme"), L("Rectangle entier, ou triangle : la moitié qui reste quand un coin est coupé en diagonale (pour suivre une berge)."));
        ImGui.SetNextItemWidth(-float.Epsilon);
        if (ImGui.BeginCombo("##water_shape", ShapeName(area.Shape)))
        {
            foreach (var shape in Shapes)
            {
                if (ImGui.Selectable(ShapeName(shape), shape == area.Shape) && shape != area.Shape)
                    state.ChangeWater(item, area, area with { Shape = shape }, L("eau : changer la forme"));
            }
            ImGui.EndCombo();
        }

        Flag(item, area, L("Invisible"), L("L'eau n'est pas dessinée, mais on y nage et les bateaux y flottent."), area.Invisible,
            v => area with { Invisible = v }, "##water_invisible");
        Flag(item, area, L("Profondeur limitée"), L("Option du jeu pour les eaux peu profondes (aucune surface du jeu ne l'utilise)."), area.LimitedDepth,
            v => area with { LimitedDepth = v }, "##water_depth");
        Flag(item, area, L("Sans masque"), L("Option « NoStencil » du jeu (aucune surface du jeu ne l'utilise)."), area.NoStencil,
            v => area with { NoStencil = v }, "##water_stencil");

        Widgets.Property(L("Transparence des coins"), L("Valeurs a1 à a4 du fichier (26 presque partout dans le jeu)."));
        float width = Widgets.SplitWidth(4);
        int[] alpha = [area.Alpha1, area.Alpha2, area.Alpha3, area.Alpha4];
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.SetNextItemWidth(width);
            int value = alpha[i];
            if (ImGui.DragInt($"##water_alpha{i}", ref value, 0.5f, 0, 255, "%d", ImGuiSliderFlags.AlwaysClamp))
            {
                alpha[i] = value;
                state.PreviewWater(item, area with { Alpha1 = alpha[0], Alpha2 = alpha[1], Alpha3 = alpha[2], Alpha4 = alpha[3] });
            }
            Track(item, area, L("eau : transparence"));
        }
    }

    private void Side(WaterRef item, WaterArea area, ref WaterArea current, string id, float value, Vector4 color, float width,
        Func<float, WaterArea> with, bool first = false)
    {
        if (!first)
            ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        if (Widgets.AxisField(id, ref value, color, width, 1f, "%.0f"))
        {
            current = with(value).Snapped();
            state.PreviewWater(item, current);
        }
        Track(item, area, L("eau : changer un bord"));
    }

    private void Flag(WaterRef item, WaterArea area, string label, string tooltip, bool value, Func<bool, WaterArea> with, string id)
    {
        Widgets.Property(label, tooltip);
        if (ImGui.Checkbox(id, ref value))
            state.ChangeWater(item, area, with(value), L("eau : option"));
    }

    // Called after a field: remembers the values when it is grabbed, records an undo step when it is released.
    private void Track(WaterRef item, WaterArea area, string description)
    {
        if (ImGui.IsItemActivated())
            _editStart = area;
        if (ImGui.IsItemDeactivatedAfterEdit() && state.WaterAreaOf(item) is { } now && now != _editStart)
        {
            // Already shown: put back the start, then the change as one step.
            state.PreviewWater(item, _editStart);
            state.ChangeWater(item, _editStart, now, description);
        }
    }
}
