using ImGuiNET;
using NodeRunner.App.World;

namespace NodeRunner.App.Ui;

// Length of an animal's fur in the model viewers, shown only for a model that has fur (ped_fur).
internal static class FurSlider
{
    public static void Draw(ModelViewer viewer, string id)
    {
        if (!viewer.HasFur || viewer.Shading != ViewerShading.Textured)
            return;
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(L("Fourrure"));
        ImGui.SameLine(0, 6);
        float percent = viewer.FurScale * 100f;
        ImGui.SetNextItemWidth(130f * UiTheme.Scale);
        if (ImGui.SliderFloat($"##{id}", ref percent, 0f, 300f, "%.0f %%"))
            viewer.FurScale = percent / 100f;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L("Longueur des poils : 100 % = comme dans le jeu, 0 % = peau seule (clic droit pour revenir à 100 %)"));
        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            viewer.FurScale = 1f;
    }
}
