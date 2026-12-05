using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App;

// The versions of the merge conflict being looked at: the game's in grey, ours in blue, theirs in orange; the chosen
// one gets a second, wider box.
internal sealed partial class MainForm
{
    internal static Vector4 MergeColor(MergeChoice choice) => choice switch
    {
        MergeChoice.Game => new Vector4(0.85f, 0.85f, 0.85f, 1f),
        MergeChoice.Theirs => new Vector4(1f, 0.58f, 0.18f, 1f),
        _ => new Vector4(0.3f, 0.55f, 1f, 1f),
    };

    private static Vector3 MergeTint(MergeChoice choice) => choice switch
    {
        MergeChoice.Theirs => new Vector3(1.55f, 1.0f, 0.5f),
        MergeChoice.Ours => new Vector3(0.75f, 0.95f, 1.45f),
        _ => new Vector3(1.15f, 1.15f, 1.15f),
    };

    private void DrawMergeGhosts(Matrix4x4 viewProjection)
    {
        var ghosts = _state.MergeGhosts;
        if (_modelRenderer is null || ghosts.Shown is null)
            return;
        ghosts.Update(_modelRenderer);
        if (ghosts.Model is not { } model)
            return;
        var shown = ghosts.Versions().Where(v => v.Placement is not null && !v.IsRealObject).ToList();
        foreach (var pass in new[] { ModelPass.Solid, ModelPass.Translucent })
        {
            _modelRenderer.Begin(pass);
            foreach (var version in shown)
                _modelRenderer.Draw(model, MergeGhosts.Transform(version.Placement!.Value), viewProjection, MergeTint(version.Choice));
        }
    }

    private void DrawMergeBoxes(ColorRenderer lines)
    {
        var ghosts = _state.MergeGhosts;
        if (ghosts.Shown is not { } conflict)
            return;
        var grow = (ghosts.BoundsMax - ghosts.BoundsMin) * 0.04f + new Vector3(0.05f);
        foreach (var version in ghosts.Versions())
        {
            if (version.Placement is not { } placement)
                continue;
            var transform = MergeGhosts.Transform(placement);
            var color = MergeColor(version.Choice);
            lines.AddBox(ghosts.BoundsMin, ghosts.BoundsMax, transform, color);
            if (version.Choice == conflict.Choice)
                lines.AddBox(ghosts.BoundsMin - grow, ghosts.BoundsMax + grow, transform, color);
        }
    }
}
