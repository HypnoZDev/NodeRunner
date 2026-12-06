using System.Numerics;
using ImGuiNET;
using NodeRunner.App.Ui;
using NodeRunner.App.World;

namespace NodeRunner.App;

internal sealed unsafe partial class MainForm
{
    // --- Grass brush (grass tool): left button held on the ground paints or erases tufts; a circle shows the brush ---

    private static readonly Vector4 GrassPaintColor = new(0.45f, 0.9f, 0.35f, 1f);
    private static readonly Vector4 GrassEraseColor = new(1f, 0.45f, 0.35f, 1f);

    private bool _grassDown;
    private (Point Mouse, Vector3 Camera, float Yaw, float Pitch)? _grassHoverKey;
    private (Vector3 Point, Vector3 Normal)? _grassHover;
    private Vector3? _lastDab;

    private void UpdateGrassPainting(Rectangle scene)
    {
        bool active = _state.Tool == TransformTool.Grass && !_state.IsOtherGame && _state.Features.Editing
                      && !_state.WorkshopShown && !_state.PedShown && _modelRenderer is not null && _placeBuffer is not null;
        if (!active || !_grassDown)
            StopGrassStroke();
        if (!active)
        {
            _grassHover = null;
            _grassHoverKey = null;
            return;
        }
        var mouse = _surface.PointToClient(Cursor.Position);
        if ((!_grassDown && ImGui.GetIO().WantCaptureMouse) || !scene.Contains(mouse))
        {
            _grassHover = null;
            _grassHoverKey = null;
            return;
        }
        var camera = _state.Camera;
        var key = (mouse, camera.Position, camera.Yaw, camera.Pitch);
        if (_grassHoverKey != key)
        {
            _grassHoverKey = key;
            _grassHover = null;
            int x = mouse.X - scene.X, y = mouse.Y - scene.Y;
            if (_state.IsLayerVisible(ModelLayer.LayerName)
                && _modelLayer.PickSurface(_modelRenderer!, _placeBuffer!, camera.ViewProjection((float)scene.Width / scene.Height),
                    scene.Width, scene.Height, x, y, camera.Position) is var (_, hit, normal))
                _grassHover = (hit, normal);
        }
        if (!_grassDown || _grassHover is not var (point, surfaceNormal))
            return;
        if (!_state.IsPaintingGrass)
        {
            _state.BeginGrassStroke();
            _lastDab = null;
        }
        // Dabs spaced by half the radius along the stroke.
        float spacing = Math.Max(0.2f, _state.GrassBrush.Radius * 0.5f);
        if (_lastDab is { } last && Vector3.Distance(last, point) < spacing)
            return;
        _lastDab = point;
        _state.GrassDab(_grassLayer, point, surfaceNormal);
    }

    private void StopGrassStroke()
    {
        if (_state.IsPaintingGrass)
            _state.EndGrassStroke();
        _lastDab = null;
    }

    private void DrawGrassBrush()
    {
        if (_grassHover is not var (center, surfaceNormal) || _state.Tool != TransformTool.Grass)
            return;
        var (position, size) = DockLayout.SceneArea;
        if (size.X < 1f || size.Y < 1f)
            return;
        var viewProjection = _state.Camera.ViewProjection(size.X / size.Y);
        var n = Vector3.Normalize(surfaceNormal.Z < 0.2f ? Vector3.UnitZ : surfaceNormal);
        var u = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
        var v = Vector3.Cross(n, u);
        float radius = Math.Clamp(_state.GrassBrush.Radius, 0.25f, 25f);
        uint color = Widgets.Col(_state.GrassBrush.Erasing ? GrassEraseColor : GrassPaintColor);
        var drawList = ImGui.GetForegroundDrawList();
        const int segments = 48;
        Vector2? previous = null;
        for (int i = 0; i <= segments; i++)
        {
            float angle = i * MathF.Tau / segments;
            var world = center + n * 0.1f + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * radius;
            var clip = Vector4.Transform(new Vector4(world, 1f), viewProjection);
            Vector2? screen = clip.W <= 0.01f ? null
                : position + new Vector2((clip.X / clip.W * 0.5f + 0.5f) * size.X, (0.5f - clip.Y / clip.W * 0.5f) * size.Y);
            if (previous is { } a && screen is { } b)
                drawList.AddLine(a, b, color, 2f);
            previous = screen;
        }
        var middle = Vector4.Transform(new Vector4(center, 1f), viewProjection);
        if (middle.W > 0.01f)
            drawList.AddCircleFilled(position + new Vector2((middle.X / middle.W * 0.5f + 0.5f) * size.X, (0.5f - middle.Y / middle.W * 0.5f) * size.Y), 3f, color);
    }
}
