using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.NavMeshes;

namespace NodeRunner.App.Ui;

// Properties panel while the navmesh tool is on: selected polygons and their options (where and how peds walk).
internal sealed class NavMeshProperties(AppState state, NavMeshLayer layer)
{
    public void Draw()
    {
        if (Widgets.Section(L("Navmesh"), "navmesh_tool"))
        {
            if (Widgets.BeginProperties("##navmesh_tool"))
            {
                int tiles = state.NavMeshEdits.Tiles.Count;
                Widgets.PropertyText(L("Tuiles modifiées"), tiles == 0 ? L("aucune") : $"{tiles} .ynv");
                Widgets.EndProperties();
            }
            Widgets.Hint(L("Le navmesh est le sol où les PNJ savent marcher, découpé en tuiles de 150 m. ")
                + L("Une tuile modifiée est écrite dans le projet au Ctrl+S et ajoutée à la ressource à l'export FiveM."), wrap: true);
        }

        DrawAdding();

        var selection = state.SelectedNavPolygons;
        if (selection.Count == 0)
        {
            ImGui.Dummy(new Vector2(0, 4));
            Widgets.Hint(L("Clic sur un polygone du navmesh pour le sélectionner. Ctrl+clic : en ajouter ou en retirer. ")
                + L("Glisser : tous les polygones visibles dans le rectangle. Échap : tout désélectionner."), wrap: true);
            return;
        }

        var flags = layer.FlagsOf(selection);
        if (Widgets.Section(L($"Sélection ({selection.Count})"), "navmesh_selection"))
        {
            if (Widgets.BeginProperties("##navmesh_selection"))
            {
                var tileNames = selection.Select(p => p.Tile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                Widgets.PropertyText(L("Tuile"), tileNames.Count == 1 ? tileNames[0] : L($"{tileNames.Count} tuiles"));
                if (selection.Count == 1)
                {
                    var polygon = selection.First();
                    Widgets.PropertyText(L("Polygone"), $"n° {polygon.Polygon}");
                    if (layer.CornersOf(polygon) is { } corners)
                    {
                        Widgets.PropertyText(L("Coins"), corners.Count.ToString());
                        Widgets.PropertyText(L("Surface"), $"{Area(corners):0.0} m²");
                    }
                }
                int changed = flags.Count(f => f.Shown != f.Own);
                Widgets.PropertyText(L("Modifiés"), changed == 0 ? L("aucun") : changed.ToString());
                Widgets.EndProperties();
            }
            if (flags.Count < selection.Count)
                Widgets.Hint(L("Certains polygones sont dans des tuiles qui ne sont plus chargées (trop loin) : approche la caméra."), wrap: true);
        }

        Widgets.Hint(L("Déplacer : flèches ou point du milieu dans la vue 3D (Ctrl : par crans). Clic sur un coin : le déplacer seul. ")
            + L("Les polygones qui partagent un coin suivent, même dans la tuile voisine ; un coin au bord d'une tuile glisse seulement le long du bord."), wrap: true);

        if (Widgets.Section(L("Options du polygone"), "navmesh_flags"))
            DrawOptions(flags);

        if (Widgets.Section(L("Refaire d'après les collisions"), "navmesh_remake"))
        {
            Widgets.Hint(L("Remplace ces polygones par d'autres calculés sur ce qui est vraiment au sol (bâtiments et props ajoutés compris) : ")
                + L("sol peu pentu, 1,80 m de place au-dessus, pas de mur trop près. Les nouveaux sont reliés au navmesh autour."), wrap: true);
            if (state.IsMakingNavMesh)
            {
                ImGui.TextDisabled(L("Calcul en cours..."));
                ImGui.SameLine();
                if (Widgets.Button(L("Annuler")))
                    state.CancelNavGeneration();
            }
            else if (Widgets.Button(L("Refaire d'après les collisions")))
                state.RemakeNavPolygons(layer);
        }

        ImGui.Dummy(new Vector2(0, 4));
        if (Widgets.Button(L("Supprimer")))
            state.DeleteNavPolygons(layer);
        ImGui.SameLine();
        if (Widgets.Button(L("Désélectionner")))
            state.SelectNavPolygons([], CollisionSelectMode.Replace);
    }

    // Adding a polygon: a button, then the corners are clicked in the 3D view.
    private void DrawAdding()
    {
        ImGui.Dummy(new Vector2(0, 4));
        if (state.NavDraw is not { } corners)
        {
            if (Widgets.Button(L("Ajouter un polygone")))
                state.NavDraw = [];
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                ImGui.SetTooltip(L("Clique les coins du nouveau polygone dans la vue 3D, puis sur le premier coin (ou Entrée).\n")
                    + L("Ses côtés posés sur ceux des polygones voisins sont reliés à eux : les PNJ passent de l'un à l'autre."));
            return;
        }
        Widgets.Hint(L($"Ajout d'un polygone : {corners.Count} coin(s). Clique les coins dans la vue 3D (ils se collent aux coins du navmesh), ")
            + L("puis sur le premier coin ou Entrée. Retour arrière : enlever le dernier coin."), wrap: true);
        if (Widgets.Button(L("Créer le polygone")) && corners.Count > 0)
        {
            if (state.AddNavPolygon(layer, corners) is not null)
                corners.Clear();
        }
        ImGui.SameLine();
        if (Widgets.Button(L("Arrêter")))
            state.NavDraw = null;
    }

    private void DrawOptions(List<(NavMeshPolygonRef Polygon, NavMeshPolygonFlags Shown, NavMeshPolygonFlags Own)> flags)
    {
        Widgets.Hint(L("Ce que le jeu sait de ces polygones pour y faire marcher les PNJ. Survole une option pour son effet."), wrap: true);
        if (flags.Count == 0)
            return;
        foreach (var (option, label, effect) in Options())
        {
            int with = flags.Count(f => f.Shown.Has(option));
            bool all = with == flags.Count;
            bool some = with > 0 && !all;
            bool ticked = all;
            bool changed = flags.Any(f => f.Shown.Has(option) != f.Own.Has(option));
            string text = (some ? L($"{label} (certains)") : label) + (changed ? " *" : "");
            if (ImGui.Checkbox($"{text}##navflag{(int)option}", ref ticked))
                state.SetNavOption(flags, option, !all, label);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                ImGui.SetTooltip(changed ? effect + "\n" + L("* changé par le projet") : effect);
        }
    }

    private static (NavMeshOption Option, string Label, string Effect)[] Options() =>
    [
        (NavMeshOption.Pavement, L("Trottoir / chemin"), L("Les piétons préfèrent y marcher.")),
        (NavMeshOption.Road, L("Route"), L("Chaussée : les piétons l'évitent et ne la traversent qu'aux passages.")),
        (NavMeshOption.Interior, L("Intérieur"), L("Sol d'un intérieur (bâtiment, MLO).")),
        (NavMeshOption.Water, L("Eau"), L("Eau profonde : on y nage.")),
        (NavMeshOption.ShallowWater, L("Eau peu profonde"), L("On y marche dans l'eau.")),
        (NavMeshOption.SteepSlope, L("Pente raide"), L("Trop pentu : les PNJ l'évitent.")),
        (NavMeshOption.TrainTrack, L("Voie ferrée"), L("Rails : les PNJ l'évitent.")),
        (NavMeshOption.FlatGround, L("Sol plat"), L("Sol sans pente.")),
        (NavMeshOption.Underground, L("Souterrain"), L("Sous la surface (tunnels, sous-sols).")),
    ];

    private static float Area(IReadOnlyList<Vector3> corners)
    {
        var sum = Vector3.Zero;
        for (int i = 1; i < corners.Count - 1; i++)
            sum += Vector3.Cross(corners[i] - corners[0], corners[i + 1] - corners[0]);
        return sum.Length() / 2f;
    }
}
