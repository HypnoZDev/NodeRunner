using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// The Red Dead Redemption object clicked in the 3D view: where it stands and the files it comes from, read only.
internal sealed partial class PropertiesPanel
{
    private void DrawRdr()
    {
        var rdr = state.Rdr;
        if (state.Gta4Selection is not { } entity || rdr.Scene is not { } scene)
        {
            ImGui.Dummy(new Vector2(0, 6));
            ImGui.TextColored(UiTheme.TextMuted, L("Aucun objet sélectionné"));
            Widgets.Hint(L("Clic gauche sur un objet de la carte pour voir ses propriétés (lecture seule)."), wrap: true);
            return;
        }

        string name = scene.Names.Describe(entity.ArchetypeHash);
        var archetype = scene.Library.GetArchetype(entity.ArchetypeHash);

        ImGui.Dummy(new Vector2(0, 2));
        ImGui.PushFont(UiTheme.TitleFont);
        ImGui.TextUnformatted(Widgets.Fit(name, ImGui.GetContentRegionAvail().X));
        ImGui.PopFont();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
            ImGui.SetTooltip(name);
        Widgets.Hint(L($"{rdr.GameName} : lecture seule"));
        ImGui.Dummy(new Vector2(0, 4));

        float buttonWidth = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f;
        if (Widgets.Button(L($"{Icons.Crosshair}  Aller à l'objet"), L("Placer la caméra devant l'objet"), buttonWidth))
            state.FocusOn(entity);
        ImGui.SameLine();
        string position = state.FormatPosition(entity.Position);
        if (Widgets.Button(L($"{Icons.Copy}  Copier la position"), L($"Copier {position}"), buttonWidth))
            ImGui.SetClipboardText(position);

        if (Widgets.Section(L("Transformation"), "rdr_transform") && Widgets.BeginProperties("##rdr_transform"))
        {
            var p = entity.Position;
            var angles = EulerAngles.FromQuaternion(entity.Orientation);
            Widgets.PropertyText(L("Position"), Invariant($"{p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}"),
                L("Mètres. X = est, Y = nord, Z = haut. Bâtiments et sol : le milieu du modèle (le jeu les modélise déjà à leur place)."));
            Widgets.PropertyText(L("Rotation (°)"), Invariant($"{angles.X:0.0}, {angles.Y:0.0}, {angles.Z:0.0}"), L("Degrés autour des axes X, Y et Z."));
            Widgets.EndProperties();
        }

        if (Widgets.Section(L("Fichiers"), "rdr_files") && Widgets.BeginProperties("##rdr_files"))
        {
            FileRow(L("Placement"), entity.Map?.FilePath);
            FileRow(L("Modèle"), archetype is null ? null : scene.Models.Locate(archetype)?.Path);
            if (archetype is { TextureDictionaryHash: not 0 })
                FileRow(L("Textures"), scene.Textures.Locate(archetype.TextureDictionaryHash));
            Widgets.EndProperties();
        }

        if (archetype is not null && Widgets.Section(L("Modèle"), "rdr_model", defaultOpen: false) && Widgets.BeginProperties("##rdr_model"))
        {
            var size = archetype.BoundsMax - archetype.BoundsMin;
            Widgets.PropertyText(L("Taille"), Invariant($"{size.X:0.0} x {size.Y:0.0} x {size.Z:0.0} m"));
            Widgets.PropertyText(L("Distance d'affichage"), Invariant($"{scene.Library.DrawDistance(entity):0} m"));
            Widgets.PropertyText(L("Type"), archetype.AssetType == ArchetypeAssetType.Fragment ? L("fragment (.wft)") : L("dictionnaire de modèles (.wvd)"));
            Widgets.EndProperties();
        }
    }
}
