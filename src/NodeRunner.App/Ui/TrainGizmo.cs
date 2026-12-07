using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Trains;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// 3D handles on the selected points of a train track (move tool): an arrow per axis to move them along it, a dot in the
// middle to move them flat. Ctrl = steps; Escape cancels. The track follows live; one undo step on release.
internal sealed class TrainGizmo(AppState state)
{
    private const float HoverDistance = 10f;   // Pixels.
    private const float ArrowPixels = 80f;

    private enum Part { None, Axis, Center }

    private readonly record struct Handle(Part Part, int Axis = 0);

    private sealed class Drag
    {
        public required Handle Handle;
        public required Vector3 Pivot;
        public required int Track;
        public required TrainTrackState Start;
        public required int[] Indices;
        public float StartParameter;
        public Vector3 StartHit;
        public Vector3 Delta;
        public string Feedback = "";
    }

    private Drag? _drag;
    private Handle _hovered;

    // Per frame.
    private Matrix4x4 _viewProjection;
    private Vector2 _origin, _size;
    private Vector3 _rayOrigin, _rayDirection, _pivot;
    private float _unit;

    private static readonly Vector3[] Axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly Vector4[] AxisColors = [UiTheme.AxisX, UiTheme.AxisY, UiTheme.AxisZ];

    public bool IsHovered => _hovered.Part != Part.None;

    public bool IsDragging => _drag is not null;

    public void Update(bool blocked)
    {
        _hovered = default;
        if (state.Tool != TransformTool.Move || !state.CanEditTrains || state.SelectedTrainTrack is not { } track
            || state.SelectedTrainNodes is not { Count: > 0 } indices)
        {
            if (_drag is { } lost)
                state.PreviewTrainTrack(lost.Track, lost.Start);
            _drag = null;
            return;
        }
        var pivot = _drag?.Pivot ?? indices.Aggregate(Vector3.Zero, (a, i) => a + track.Nodes[i].Position) / indices.Count;
        if (!SetUpFrame(pivot))
            return;

        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (_drag is { } drag)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            {
                state.PreviewTrainTrack(drag.Track, drag.Start);
                _drag = null;
            }
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                EndDrag(drag);
            else
                UpdateDrag(drag, io.KeyCtrl);
        }
        else if (!blocked && !io.WantCaptureMouse && Inside(mouse))
        {
            _hovered = FindHovered(mouse);
            if (_hovered.Part != Part.None && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                BeginDrag(_hovered, pivot, track, indices);
        }
        if (_drag is not null || IsHovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Draw(mouse);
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

    private void BeginDrag(Handle handle, Vector3 pivot, TrainTrack track, IReadOnlyList<int> indices)
    {
        var drag = new Drag { Handle = handle, Pivot = pivot, Track = track.Number, Start = track.State, Indices = [.. indices] };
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
        Vector3 delta;
        if (drag.Handle.Part == Part.Axis)
        {
            if (GizmoMath.ClosestAxisParameter(drag.Pivot, Axes[drag.Handle.Axis], _rayOrigin, _rayDirection) is not { } t)
                return;
            float distance = t - drag.StartParameter;
            if (snap)
                distance = GizmoMath.Snap(distance, step);
            delta = Axes[drag.Handle.Axis] * distance;
            drag.Feedback = L($"Déplacement {distance:0.00} m");
        }
        else
        {
            if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drag.Pivot, Vector3.UnitZ) is not { } hit)
                return;
            delta = hit - drag.StartHit;
            delta.Z = 0;
            if (snap)
                delta = new Vector3(GizmoMath.Snap(delta.X, step), GizmoMath.Snap(delta.Y, step), 0);
            drag.Feedback = L($"Déplacement {delta.Length():0.00} m");
        }
        if (delta == drag.Delta)
            return;
        drag.Delta = delta;
        state.PreviewTrainTrack(drag.Track, drag.Start with { Nodes = TrainTrackEditing.Move(drag.Start.Nodes, drag.Indices, delta) });
    }

    private void EndDrag(Drag drag)
    {
        _drag = null;
        state.PreviewTrainTrack(drag.Track, drag.Start);
        if (drag.Delta == Vector3.Zero)
            return;
        var after = drag.Start with { Nodes = TrainTrackEditing.Move(drag.Start.Nodes, drag.Indices, drag.Delta) };
        state.ChangeTrainTrack(drag.Track, drag.Start, after,
            drag.Indices.Length == 1 ? L($"voie {drag.Track} : déplacer le point {drag.Indices[0]}") : L($"voie {drag.Track} : déplacer {drag.Indices.Length} points"));
    }

    // --- Drawing ---

    private void Draw(Vector2 mouse)
    {
        var shift = _drag?.Delta ?? Vector3.Zero;
        if (!TryProject(_pivot + shift, out var center))
            return;
        var draw = ImGui.GetBackgroundDrawList();
        draw.PushClipRect(_origin, _origin + _size, true);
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

    private uint Color(Handle handle, Vector4 baseColor)
    {
        bool active = _drag?.Handle == handle || _hovered == handle;
        var color = active ? Vector4.Lerp(baseColor, Vector4.One, 0.5f) with { W = 1f } : baseColor with { W = 1f };
        if (_drag is not null && !active)
            color.W = 0.35f;
        return ImGui.GetColorU32(color);
    }
}
