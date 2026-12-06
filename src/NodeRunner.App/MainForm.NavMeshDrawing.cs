using System.Numerics;
using ImGuiNET;
using NodeRunner.App.Ui;
using NodeRunner.App.World;

namespace NodeRunner.App;

internal sealed unsafe partial class MainForm
{
    // --- Drawing a new navmesh polygon (navmesh tool): a click puts a corner, a click on the first corner (or Enter)
    // makes the polygon ---

    private const float NavSnap = 0.4f;
    private static readonly Vector4 NavDrawColor = new(0.3f, 1f, 0.55f, 1f);

    private (Point Mouse, Vector3 Camera, float Yaw, float Pitch, int Corners)? _navHoverKey;
    private Vector3? _navHover;
    private bool _navHoverCloses;

    // Where a click would put the next corner: on the ground or an object under the mouse, else level with the last
    // corner; onto a navmesh corner or the first corner when near.
    private void UpdateNavDrawing(Rectangle scene)
    {
        _state.FinishNavGeneration(_navMeshLayer);
        if (_state.Tool != TransformTool.NavMesh)
            _state.NavDraw = null;
        if (_state.NavDraw is not { } corners || _modelRenderer is null || _placeBuffer is null)
        {
            _navHover = null;
            return;
        }
        var mouse = _surface.PointToClient(Cursor.Position);
        if (ImGui.GetIO().WantCaptureMouse || !scene.Contains(mouse))
        {
            _navHover = null;
            _navHoverKey = null;
            return;
        }
        var camera = _state.Camera;
        var key = (mouse, camera.Position, camera.Yaw, camera.Pitch, corners.Count);
        if (_navHoverKey == key)
            return;
        _navHoverKey = key;
        _navHover = null;
        _navHoverCloses = false;
        int x = mouse.X - scene.X, y = mouse.Y - scene.Y;
        Vector3? point = null;
        if (_state.IsLayerVisible(ModelLayer.LayerName)
            && _modelLayer.PickSurface(_modelRenderer, _placeBuffer, camera.ViewProjection((float)scene.Width / scene.Height),
                scene.Width, scene.Height, x, y, camera.Position) is var (_, hit, _))
            point = hit;
        else if (corners.Count > 0 && ViewRay(new Vector2(x, y), new Vector2(scene.Width, scene.Height)) is { } ray
            && MathF.Abs(ray.Direction.Z) > 1e-4f)
        {
            float t = (corners[^1].Z - ray.Origin.Z) / ray.Direction.Z;
            if (t > 0f)
                point = ray.Origin + ray.Direction * t;
        }
        if (point is not { } at)
            return;
        if (corners.Count >= 3 && Vector3.Distance(at, corners[0]) < NavSnap)
        {
            _navHover = corners[0];
            _navHoverCloses = true;
            return;
        }
        _navHover = _navMeshLayer.NearestVertex(at, NavSnap) ?? at;
    }

    // A click while drawing: a corner, or the polygon when on the first corner.
    private void AddNavCorner()
    {
        if (_state.NavDraw is not { } corners || _navHover is not { } at)
            return;
        if (_navHoverCloses)
        {
            FinishNavPolygon();
            return;
        }
        if (corners.Count >= AppState.MaxNavCorners)
        {
            _state.Notify(L($"Au plus {AppState.MaxNavCorners} coins par polygone."), warning: true);
            return;
        }
        corners.Add(at);
        _navHoverKey = null;
    }

    private void FinishNavPolygon()
    {
        if (_state.NavDraw is not { } corners)
            return;
        if (_state.AddNavPolygon(_navMeshLayer, corners) is not null)
            corners.Clear();
        _navHoverKey = null;
    }

    private void DrawNavDrawing()
    {
        if (_state.NavDraw is not { } corners)
            return;
        var (position, size) = DockLayout.SceneArea;
        if (size.X < 1f || size.Y < 1f)
            return;
        var viewProjection = _state.Camera.ViewProjection(size.X / size.Y);
        Vector2? Screen(Vector3 world)
        {
            var clip = Vector4.Transform(new Vector4(world + new Vector3(0, 0, 0.1f), 1f), viewProjection);
            if (clip.W <= 0.01f)
                return null;
            return position + new Vector2((clip.X / clip.W * 0.5f + 0.5f) * size.X, (0.5f - clip.Y / clip.W * 0.5f) * size.Y);
        }
        var drawList = ImGui.GetForegroundDrawList();
        uint color = Widgets.Col(NavDrawColor);
        var points = corners.Select(Screen).ToList();
        if (_navHover is { } hover && !_navHoverCloses)
            points.Add(Screen(hover));
        for (int i = 0; i + 1 < points.Count; i++)
        {
            if (points[i] is { } a && points[i + 1] is { } b)
                drawList.AddLine(a, b, color, 2f);
        }
        if (points.Count >= 3 && points[0] is { } first && points[^1] is { } last)
            drawList.AddLine(last, first, Widgets.Col(NavDrawColor with { W = _navHoverCloses ? 1f : 0.4f }), _navHoverCloses ? 2f : 1.5f);
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i] is { } at)
                drawList.AddCircleFilled(at, i == 0 && _navHoverCloses ? 7f : 4.5f, color);
        }
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (!io.WantCaptureMouse && mouse.X >= position.X && mouse.Y >= position.Y && mouse.X < position.X + size.X && mouse.Y < position.Y + size.Y)
        {
            string hint = _navHover is null ? L("Vise le sol")
                : _navHoverCloses ? L("Clic : créer le polygone")
                : L($"Coin {corners.Count + 1} · Entrée : créer · Retour arrière : enlever le dernier · Échap : arrêter");
            drawList.AddText(mouse + new Vector2(14, 10), Widgets.Col(new Vector4(1, 1, 1, 0.9f)), hint);
        }
    }
}
