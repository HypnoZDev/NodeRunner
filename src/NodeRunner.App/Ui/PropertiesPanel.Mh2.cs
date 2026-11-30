using System.Numerics;
using ImGuiNET;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// The Manhunt 2 object clicked in the 3D view: where it stands, what the level's files say of it and the files it
// comes from, read only.
internal sealed partial class PropertiesPanel
{
    private void DrawMh2()
    {
        var world = state.Manhunt2;
        if (state.Gta4Selection is not { } entity || world.Level is not { } level)
        {
            ImGui.Dummy(new Vector2(0, 6));
            ImGui.TextColored(UiTheme.TextMuted, L("Aucun objet sélectionné"));
            Widgets.Hint(L("Clic gauche sur un objet du niveau pour voir ses propriétés (lecture seule)."), wrap: true);
            return;
        }

        string name = level.Names.Describe(entity.ArchetypeHash);
        var archetype = level.Library.GetArchetype(entity.ArchetypeHash);
        bool placed = level.Placements.TryGetValue(entity, out var source);

        ImGui.Dummy(new Vector2(0, 2));
        ImGui.PushFont(UiTheme.TitleFont);
        ImGui.TextUnformatted(Widgets.Fit(name, ImGui.GetContentRegionAvail().X));
        ImGui.PopFont();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
            ImGui.SetTooltip(name);
        Widgets.Hint(placed ? L($"{world.GameName} : objet placé, lecture seule") : L($"{world.GameName} : morceau du décor, lecture seule"));
        ImGui.Dummy(new Vector2(0, 4));

        float buttonWidth = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f;
        if (Widgets.Button(L($"{Icons.Crosshair}  Aller à l'objet"), L("Placer la caméra devant l'objet"), buttonWidth))
            state.FocusOn(entity);
        ImGui.SameLine();
        string position = state.FormatPosition(entity.Position);
        if (Widgets.Button(L($"{Icons.Copy}  Copier la position"), L($"Copier {position}"), buttonWidth))
            ImGui.SetClipboardText(position);

        if (Widgets.Section(L("Transformation"), "mh2_transform") && Widgets.BeginProperties("##mh2_transform"))
        {
            var p = entity.Position;
            var angles = EulerAngles.FromQuaternion(entity.Orientation);
            Widgets.PropertyText(L("Position"), Invariant($"{p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}"),
                placed ? L("Mètres, Z = haut, comme dans entity_pc.inst.") : L("Mètres, Z = haut. Le décor est modélisé à sa place : position à l'origine."));
            Widgets.PropertyText(L("Rotation (°)"), Invariant($"{angles.X:0.0}, {angles.Y:0.0}, {angles.Z:0.0}"), L("Degrés autour des axes X, Y et Z."));
            Widgets.EndProperties();
        }

        if (placed && Widgets.Section(L("Dans le niveau"), "mh2_placement") && Widgets.BeginProperties("##mh2_placement"))
        {
            var (placement, record) = source;
            Widgets.PropertyText(L("Nom"), placement.Name, L("Nom de l'objet dans entity_pc.inst (les scripts du niveau l'utilisent)."));
            Widgets.PropertyText(L("Fiche"), placement.Record, L("Fiche des fichiers .glg qui décrit cette sorte d'objet."));
            string kind = record.Class ?? placement.Class;
            if (kind.Length > 0)
                Widgets.PropertyText(L("Classe"), kind, L("Sorte d'objet pour le jeu (porte, lumière, objet à ramasser...)."));
            if (record.Flags.Count > 0)
                Widgets.PropertyText(L("Options"), string.Join(", ", record.Flags.Order(StringComparer.OrdinalIgnoreCase)), L("Options de la fiche (.glg)."));
            Widgets.EndProperties();
        }

        if (Widgets.Section(L("Fichiers"), "mh2_files") && Widgets.BeginProperties("##mh2_files"))
        {
            FileRow(L("Placement"), entity.Map?.FilePath);
            FileRow(L("Modèle"), archetype is null ? null : level.Models.Locate(archetype)?.Path);
            if (archetype is { TextureDictionaryHash: not 0 })
                FileRow(L("Textures"), level.Textures.Locate(archetype.TextureDictionaryHash));
            Widgets.EndProperties();
        }

        if (archetype is not null && Widgets.Section(L("Modèle"), "mh2_model", defaultOpen: false) && Widgets.BeginProperties("##mh2_model"))
        {
            var size = archetype.BoundsMax - archetype.BoundsMin;
            Widgets.PropertyText(L("Taille"), Invariant($"{size.X:0.0} x {size.Y:0.0} x {size.Z:0.0} m"));
            Widgets.PropertyText(L("Distance d'affichage"), Invariant($"{level.Library.DrawDistance(entity):0} m"));
            Widgets.EndProperties();
        }
    }
}
