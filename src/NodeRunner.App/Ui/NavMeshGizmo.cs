using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// 3D handles on the selected navmesh polygons (navmesh tool): an arrow per axis to move them along it, a dot in the
// middle to move them flat. Ctrl = steps; Escape cancels. Every polygon sharing a moved corner follows, in the tile
// next door too; a corner on the side of its tile only slides along it (no gap between the tiles). The corners are
// dots: a click on one puts the handles on it, to move that corner alone; a click on it again goes back.
internal sealed class NavMeshGizmo(AppState state, NavMeshLayer layer)
{
    private const float HoverDistance = 10f;   // Pixels.
    private const float ArrowPixels = 80f;
    private const float CornerPixels = 7f;
    private const int MaxCornerDots = 400;

    private enum Part { None, Axis, Center }

    private readonly record struct Handle(Part Part, int Axis = 0);

    private sealed class Drag
    {
        public required Handle Handle;
        public required Vector3 Pivot;
        public required List<NavMeshLayer.ShownVertex> Vertices;
        public required List<NavMeshLayer.MovedOutline> Outlines;
        public float StartParameter;
        public Vector3 StartHit;
        public Vector3 Delta;
        public string Feedback = "";
    }

    private Drag? _drag;
    private Handle _hovered;
    private List<Vector3> _corners = [];
    private (int Selection, int Shown) _cornersVersion = (-1, -1);
    private Vector3? _activeCorner;
    private int _activeSelection = -1;
    private int _hoveredCorner = -1;

    // Per frame.
    private Matrix4x4 _viewProjection;
    private Vector2 _origin, _size;
    private Vector3 _rayOrigin, _rayDirection, _pivot;
    private float _unit;

    private static readonly Vector3[] Axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly Vector4[] AxisColors = [UiTheme.AxisX, UiTheme.AxisY, UiTheme.AxisZ];

    public bool IsHovered => _hovered.Part != Part.None || _hoveredCorner >= 0;

    public bool IsDragging => _drag is not null;

    public void Update(bool blocked)
    {
        _hovered = default;
        _hoveredCorner = -1;
        var selection = state.SelectedNavPolygons;
        if (state.Tool != TransformTool.NavMesh || selection.Count == 0 || state.NavDraw is not null)
        {
            _drag = null;
            _corners = [];
            _activeCorner = null;
            return;
        }
        if (_activeSelection != state.NavSelectionVersion)
        {
            _activeSelection = state.NavSelectionVersion;
            _activeCorner = null;
        }
        if (_cornersVersion != (state.NavSelectionVersion, layer.ShownVersion))
        {
            _cornersVersion = (state.NavSelectionVersion, layer.ShownVersion);
            _corners = layer.SelectionCorners(selection);
        }
        if (_corners.Count == 0)
            return;
        var pivot = _drag?.Pivot ?? _activeCorner ?? _corners.Aggregate(Vector3.Zero, (a, b) => a + b) / _corners.Count;
        if (!SetUpFrame(pivot))
            return;

        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (_drag is { } drag)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                _drag = null;
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                EndDrag(drag);
            else
                UpdateDrag(drag, io.KeyCtrl);
        }
        else if (!blocked && !io.WantCaptureMouse && Inside(mouse))
        {
            _hovered = FindHovered(mouse);
            if (_hovered.Part == Part.None)
                _hoveredCorner = FindCorner(mouse);
            if (_hovered.Part != Part.None && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                BeginDrag(_hovered, pivot);
            else if (_hoveredCorner >= 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                var corner = _corners[_hoveredCorner];
                _activeCorner = _activeCorner is { } active && Vector3.Distance(active, corner) < 0.02f ? null : corner;
            }
        }
        if (_drag is not null || IsHovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Draw(mouse);
    }

    private int FindCorner(Vector2 mouse)
    {
        if (_corners.Count > MaxCornerDots)
            return -1;
        int best = -1;
        float bestDistance = CornerPixels;
        for (int i = 0; i < _corners.Count; i++)
        {
            if (!TryProject(_corners[i], out var at))
                continue;
            float distance = Vector2.Distance(mouse, at);
            if (distance < bestDistance)
                (best, bestDistance) = (i, distance);
        }
        return best;
    }

    // --- Frame ---

    private bool SetUpFrame(Vector3 pivot)
    {
        var (position, size) = DockLayout.SceneArea;
        _origin = new Vector2(MathF.Round(position.X), MathF.Round(position.Y));
        _size = new Vector2(MathF.Max(1f, MathF.Round(size.X)), MathF.Max(1f, MathF.Round(size.Y)));
        var camera = state.Camera;
        _viewProjection = camera.ViewProjection(_size.X / _size.Y);
        _pivot = pivot;
        float depth = Vector3.Dot(pivot - camera.Position, camera.Forward);
        if (depth < camera.NearPlane * 2f || !Matrix4x4.Invert(_viewProjection, out var inverse))
            return false;
        _unit = 2f * depth * MathF.Tan(camera.FieldOfView * 0.5f) / _size.Y;

        // From the camera through the mouse on the near plane (depth 1 with the reversed-Z projection).
        var mouse = ImGui.GetIO().MousePos;
        var ndc = new Vector2((mouse.X - _origin.X) / _size.X * 2f - 1f, 1f - (mouse.Y - _origin.Y) / _size.Y * 2f);
        var near = Vector4.Transform(new Vector4(ndc, 1f, 1f), inverse);
        _rayOrigin = camera.Position;
        _rayDirection = Vector3.Normalize(new Vector3(near.X, near.Y, near.Z) / near.W - camera.Position);
        return true;
    }

    private bool Inside(Vector2 p) => p.X >= _origin.X && p.Y >= _origin.Y && p.X < _origin.X + _size.X && p.Y < _origin.Y + _size.Y;

    private bool TryProject(Vector3 point, out Vector2 screen)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), _viewProjection);
        if (clip.W < 0.01f)
        {
            screen = default;
            return false;
        }
        screen = _origin + new Vector2((clip.X / clip.W * 0.5f + 0.5f) * _size.X, (0.5f - clip.Y / clip.W * 0.5f) * _size.Y);
        return true;
    }

    private Vector3 Tip(int axis) => _pivot + Axes[axis] * (ArrowPixels * _unit);

    private Handle FindHovered(Vector2 mouse)
    {
        if (!TryProject(_pivot, out var center))
            return default;
        if (Vector2.Distance(mouse, center) < 9f)
            return new Handle(Part.Center);
        var best = default(Handle);
        float bestDistance = HoverDistance;
        for (int a = 0; a < 3; a++)
        {
            if (!TryProject(Tip(a), out var tip))
                continue;
            float distance = GizmoMath.DistanceToSegment(mouse, center, tip);
            if (distance < bestDistance)
                (best, bestDistance) = (new Handle(Part.Axis, a), distance);
        }
        return best;
    }

    // --- Dragging ---

    private void BeginDrag(Handle handle, Vector3 pivot)
    {
        var places = _activeCorner is { } corner ? [corner] : _corners;
        var (vertices, outlines) = layer.VerticesAt(places);
        if (vertices.Count == 0)
            return;
        if (vertices.Any(layer.NeighbourMissing))
        {
            state.Notify(L("La tuile voisine n'est pas encore chargée : approche la caméra du bord de la tuile, puis recommence."), warning: true);
            return;
        }
        var drag = new Drag { Handle = handle, Pivot = pivot, Vertices = vertices, Outlines = outlines };
        if (handle.Part == Part.Axis)
        {
            if (GizmoMath.ClosestAxisParameter(pivot, Axes[handle.Axis], _rayOrigin, _rayDirection) is not { } t)
                return;
            drag.StartParameter = t;
        }
        else
        {
            if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, pivot, Vector3.UnitZ) is not { } hit)
                return;
            drag.StartHit = hit;
        }
        _drag = drag;
    }

    private void UpdateDrag(Drag drag, bool snap)
    {
        float step = MathF.Max(state.Settings.SnapMove, 0.01f);
        if (drag.Handle.Part == Part.Axis)
        {
            if (GizmoMath.ClosestAxisParameter(drag.Pivot, Axes[drag.Handle.Axis], _rayOrigin, _rayDirection) is not { } t)
                return;
            float distance = t - drag.StartParameter;
            if (snap)
                distance = GizmoMath.Snap(distance, step);
            drag.Delta = Axes[drag.Handle.Axis] * distance;
            drag.Feedback = L($"Déplacement {distance:0.00} m");
        }
        else
        {
            if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drag.Pivot, Vector3.UnitZ) is not { } hit)
                return;
            var delta = hit - drag.StartHit;
            delta.Z = 0;
            if (snap)
                delta = new Vector3(GizmoMath.Snap(delta.X, step), GizmoMath.Snap(delta.Y, step), 0);
            drag.Delta = delta;
            drag.Feedback = L($"Déplacement {delta.Length():0.00} m");
        }
    }

    private static Vector3 MovedTo(NavMeshLayer.ShownVertex v, Vector3 delta) =>
        NavMeshGeometry.Constrain(v.Position, v.Position + delta, v.TileMin, v.TileMax);

    private void EndDrag(Drag drag)
    {
        _drag = null;
        if (drag.Delta == Vector3.Zero)
            return;
        var moves = drag.Vertices.Select(v => (v.Vertex, To: MovedTo(v, drag.Delta), From: v.Position))
            .Where(m => Vector3.DistanceSquared(m.To, m.From) > 1e-8f).Select(m => (m.Vertex, m.To)).ToList();
        if (moves.Count == 0)
            return;
        state.MoveNavVertices(moves, _activeCorner is null ? L("navmesh : déplacer des polygones") : L("navmesh : déplacer un coin"));
        if (_activeCorner is { } corner)
            _activeCorner = corner + drag.Delta;
    }

    // --- Drawing ---

    private void Draw(Vector2 mouse)
    {
        var shift = _drag?.Delta ?? Vector3.Zero;
        var center3 = _pivot + shift;
        if (!TryProject(center3, out var center))
            return;
        var draw = ImGui.GetBackgroundDrawList();
        draw.PushClipRect(_origin, _origin + _size, true);
        if (_drag is { } drag)
            DrawMoved(draw, drag);
        else
            DrawCorners(draw);
        for (int a = 0; a < 3; a++)
        {
            if (!TryProject(Tip(a) + shift, out var tip))
                continue;
            uint color = Color(new Handle(Part.Axis, a), AxisColors[a]);
            draw.AddLine(center, tip, 0x80000000, 5f);
            draw.AddLine(center, tip, color, 2.5f);
            var along = Vector2.Distance(center, tip) > 1f ? Vector2.Normalize(tip - center) : -Vector2.UnitY;
            var across = new Vector2(-along.Y, along.X);
            draw.AddTriangleFilled(tip + along * 12f, tip + across * 6f, tip - across * 6f, color);
        }
        draw.AddCircleFilled(center, 7.5f, 0xC0000000);
        draw.AddCircleFilled(center, 6f, Color(new Handle(Part.Center), UiTheme.Accent));
        draw.PopClipRect();

        if (_drag is { Feedback.Length: > 0 } dragging)
        {
            var text = dragging.Feedback;
            var at = mouse + new Vector2(16f, 12f);
            var pad = new Vector2(6f, 3f);
            var fore = ImGui.GetForegroundDrawList();
            fore.AddRectFilled(at - pad, at + ImGui.CalcTextSize(text) + pad, 0xD0101010, 4f);
            fore.AddText(at, 0xFFFFFFFF, text);
        }
    }

    // The polygons that follow, where they go.
    private void DrawMoved(ImDrawListPtr draw, Drag drag)
    {
        uint edge = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f));
        var lift = new Vector3(0, 0, 0.09f);
        var screen = new List<Vector2>(16);
        foreach (var outline in drag.Outlines)
        {
            screen.Clear();
            for (int k = 0; k < outline.Corners.Length; k++)
            {
                var at = outline.Moved[k] >= 0 ? MovedTo(drag.Vertices[outline.Moved[k]], drag.Delta) : outline.Corners[k];
                if (!TryProject(at + lift, out var s))
                    break;
                screen.Add(s);
            }
            if (screen.Count != outline.Corners.Length)
                continue;
            for (int k = 0; k < screen.Count; k++)
                draw.AddLine(screen[k], screen[(k + 1) % screen.Count], edge, 1.5f);
        }
    }

    private void DrawCorners(ImDrawListPtr draw)
    {
        if (_corners.Count > MaxCornerDots)
            return;
        for (int i = 0; i < _corners.Count; i++)
        {
            if (!TryProject(_corners[i], out var at))
                continue;
            bool active = _activeCorner is { } chosen && Vector3.Distance(chosen, _corners[i]) < 0.02f;
            bool hovered = i == _hoveredCorner;
            draw.AddCircleFilled(at, active || hovered ? 6f : 4.5f, 0xC0000000);
            var color = active ? UiTheme.Accent : hovered ? new Vector4(1f, 1f, 1f, 1f) : new Vector4(0.9f, 0.9f, 0.9f, 0.85f);
            draw.AddCircleFilled(at, active || hovered ? 4.5f : 3f, ImGui.GetColorU32(color));
        }
    }

    private uint Color(Handle handle, Vector4 baseColor)
    {
        bool active = _drag?.Handle == handle || _hovered == handle;
        var color = active ? Vector4.Lerp(baseColor, Vector4.One, 0.5f) with { W = 1f } : baseColor with { W = 1f };
        if (_drag is not null && !active)
            color.W = 0.35f;
        return ImGui.GetColorU32(color);
    }
}
