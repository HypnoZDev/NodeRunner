using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Audio;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// 3D handles on the selected ambient zone or static emitter (move tool): an arrow per axis and a dot in the middle to move
// it, a ring to turn a zone, a dot on each side of a box (the radius of a sphere, each end of a line) to resize it.
// Ctrl = steps; Escape cancels. The zone follows live; one undo step on release.
internal sealed class AudioZoneGizmo(AppState state)
{
    private const float HoverDistance = 10f;   // Pixels.
    private const float ArrowPixels = 80f;
    private const float RingPixels = 55f;
    private const int RingSegments = 48;
    private const float TurnStep = 15f;

    private enum Part { None, Axis, Center, Ring, Side, Radius, LineEnd }

    private readonly record struct Handle(Part Part, int Axis = 0, int Sign = 1);

    private sealed class Drag
    {
        public required Handle Handle;
        public required Vector3 Pivot;
        public required AudioSelection Start;
        public Vector3 Direction;
        public float StartParameter;
        public Vector3 StartHit;
        public float StartAngle;
        public AudioSelection? After;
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
    private static readonly Vector4 SideColor = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 RingColor = new(1f, 0.8f, 0.3f, 1f);

    public bool IsHovered => _hovered.Part != Part.None;

    public bool IsDragging => _drag is not null;

    public void Update(bool blocked)
    {
        _hovered = default;
        if (state.Tool != TransformTool.Move || !state.CanEditAudio || state.SelectedAudio is not { } selected)
        {
            if (_drag is { } lost)
                state.PreviewAudio(lost.Start);
            _drag = null;
            return;
        }
        var shown = _drag?.After ?? selected;
        var pivot = PivotOf(shown);
        if (!SetUpFrame(pivot))
            return;

        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (_drag is { } drag)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            {
                state.PreviewAudio(drag.Start);
                _drag = null;
            }
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                EndDrag(drag);
            else
                UpdateDrag(drag, io.KeyCtrl);
        }
        else if (!blocked && !io.WantCaptureMouse && Inside(mouse))
        {
            _hovered = FindHovered(mouse, selected);
            if (_hovered.Part != Part.None && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                BeginDrag(_hovered, selected);
        }
        if (_drag is not null || IsHovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Draw(mouse, _drag?.After ?? selected);
    }

    private static Vector3 PivotOf(AudioSelection selection) =>
        selection.Zone is { } zone ? AudioZoneEditing.Centre(zone) : selection.Emitter!.Position;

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

    private Vector3 Tip(Vector3 pivot, int axis) => pivot + Axes[axis] * (ArrowPixels * _unit);

    private Vector3 RingPoint(Vector3 pivot, int i)
    {
        float a = MathF.Tau * i / RingSegments;
        return pivot + new Vector3(MathF.Cos(a), MathF.Sin(a), 0f) * (RingPixels * _unit);
    }

    // The dots that resize the zone: (handle, point in the world, direction it moves along).
    private static IEnumerable<(Handle Handle, Vector3 Point, Vector3 Direction)> SizeHandles(AmbientZone zone)
    {
        var p = zone.Positioning;
        switch (zone.Shape)
        {
            case AudioZoneShape.Box:
                for (int axis = 0; axis < 3; axis++)
                {
                    var dir = AudioZoneEditing.AxisOf(p, axis);
                    float half = p.Size[axis] * 0.5f;
                    yield return (new Handle(Part.Side, axis, 1), p.Centre + dir * half, dir);
                    yield return (new Handle(Part.Side, axis, -1), p.Centre - dir * half, -dir);
                }
                break;
            case AudioZoneShape.Sphere:
                yield return (new Handle(Part.Radius), p.Centre + Vector3.UnitY * p.Size.X, Vector3.UnitY);
                break;
            case AudioZoneShape.Line:
                yield return (new Handle(Part.LineEnd, 0), p.Centre, Vector3.Zero);
                yield return (new Handle(Part.LineEnd, 1), p.Size, Vector3.Zero);
                break;
        }
    }

    private Handle FindHovered(Vector2 mouse, AudioSelection selection)
    {
        if (!TryProject(_pivot, out var center))
            return default;
        if (Vector2.Distance(mouse, center) < 9f)
            return new Handle(Part.Center);
        if (selection.Zone is { } zone)
        {
            foreach (var (handle, point, _) in SizeHandles(zone))
            {
                if (TryProject(point, out var at) && Vector2.Distance(mouse, at) < 8f)
                    return handle;
            }
        }
        var best = default(Handle);
        float bestDistance = HoverDistance;
        for (int a = 0; a < 3; a++)
        {
            if (!TryProject(Tip(_pivot, a), out var tip))
                continue;
            float distance = GizmoMath.DistanceToSegment(mouse, center, tip);
            if (distance < bestDistance)
                (best, bestDistance) = (new Handle(Part.Axis, a), distance);
        }
        if (selection.Zone is not null && best.Part == Part.None)
        {
            for (int i = 0; i < RingSegments; i++)
            {
                if (TryProject(RingPoint(_pivot, i), out var s0) && TryProject(RingPoint(_pivot, i + 1), out var s1)
                    && GizmoMath.DistanceToSegment(mouse, s0, s1) < bestDistance)
                    return new Handle(Part.Ring);
            }
        }
        return best;
    }

    // --- Dragging ---

    private void BeginDrag(Handle handle, AudioSelection selection)
    {
        var drag = new Drag { Handle = handle, Pivot = _pivot, Start = selection };
        switch (handle.Part)
        {
            case Part.Axis:
                if (GizmoMath.ClosestAxisParameter(_pivot, Axes[handle.Axis], _rayOrigin, _rayDirection) is not { } t)
                    return;
                drag.Direction = Axes[handle.Axis];
                drag.StartParameter = t;
                break;
            case Part.Side or Part.Radius:
                var (_, point, direction) = SizeHandles(selection.Zone!).First(h => h.Handle == handle);
                if (GizmoMath.ClosestAxisParameter(point, direction, _rayOrigin, _rayDirection) is not { } s)
                    return;
                drag.Pivot = point;
                drag.Direction = direction;
                drag.StartParameter = s;
                break;
            case Part.LineEnd:
                var end = SizeHandles(selection.Zone!).First(h => h.Handle == handle).Point;
                if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, end, Vector3.UnitZ) is not { } endHit)
                    return;
                drag.Pivot = end;
                drag.StartHit = endHit;
                break;
            default:
                if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, _pivot, Vector3.UnitZ) is not { } hit)
                    return;
                drag.StartHit = hit;
                drag.StartAngle = MathF.Atan2(hit.Y - _pivot.Y, hit.X - _pivot.X);
                break;
        }
        _drag = drag;
    }

    private void UpdateDrag(Drag drag, bool snap)
    {
        float step = MathF.Max(state.Settings.SnapMove, 0.01f);
        var start = drag.Start;
        AudioSelection after;
        switch (drag.Handle.Part)
        {
            case Part.Axis or Part.Side or Part.Radius:
            {
                if (GizmoMath.ClosestAxisParameter(drag.Pivot, drag.Direction, _rayOrigin, _rayDirection) is not { } t)
                    return;
                float distance = t - drag.StartParameter;
                distance = snap ? GizmoMath.Snap(distance, step) : MathF.Round(distance * 100f) / 100f;
                if (drag.Handle.Part == Part.Axis)
                {
                    after = Moved(start, drag.Direction * distance);
                    drag.Feedback = L($"Déplacement {distance:0.00} m");
                }
                else
                {
                    var zone = AudioZoneEditing.Resized(start.Zone!, drag.Handle.Axis, drag.Handle.Sign, distance);
                    after = new AudioSelection(zone, null);
                    var size = zone.Positioning.Size;
                    drag.Feedback = zone.Shape == AudioZoneShape.Sphere ? L($"Rayon {size.X:0.00} m") : L($"Taille {size.X:0.00} x {size.Y:0.00} x {size.Z:0.00} m");
                }
                break;
            }
            case Part.Ring:
            {
                if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drag.Pivot, Vector3.UnitZ) is not { } hit)
                    return;
                float angle = MathF.Atan2(hit.Y - drag.Pivot.Y, hit.X - drag.Pivot.X);
                float degrees = (angle - drag.StartAngle) * 180f / MathF.PI;
                degrees = snap ? MathF.Round(degrees / TurnStep) * TurnStep : MathF.Round(degrees);
                after = new AudioSelection(AudioZoneEditing.Turned(start.Zone!, degrees), null);
                drag.Feedback = L($"Rotation {degrees:+0;-0;0}°");
                break;
            }
            default:
            {
                if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drag.Pivot, Vector3.UnitZ) is not { } hit)
                    return;
                var delta = hit - drag.StartHit;
                delta.Z = 0;
                delta = snap ? new Vector3(GizmoMath.Snap(delta.X, step), GizmoMath.Snap(delta.Y, step), 0)
                    : new Vector3(MathF.Round(delta.X * 100f) / 100f, MathF.Round(delta.Y * 100f) / 100f, 0);
                after = drag.Handle.Part == Part.LineEnd
                    ? new AudioSelection(AudioZoneEditing.LineEndMoved(start.Zone!, drag.Handle.Axis, delta), null)
                    : Moved(start, delta);
                drag.Feedback = L($"Déplacement {delta.Length():0.00} m");
                break;
            }
        }
        if (drag.After is { } previous && Same(previous, after))
            return;
        drag.After = after;
        state.PreviewAudio(after);
    }

    private static bool Same(AudioSelection a, AudioSelection b) =>
        AudioEdits.Same(a.Zone, b.Zone) && AudioEdits.Same(a.Emitter, b.Emitter);

    private static AudioSelection Moved(AudioSelection selection, Vector3 delta) => selection.Zone is { } zone
        ? new AudioSelection(AudioZoneEditing.Moved(zone, delta), null)
        : new AudioSelection(null, selection.Emitter! with { Position = selection.Emitter!.Position + delta });

    private void EndDrag(Drag drag)
    {
        _drag = null;
        state.PreviewAudio(drag.Start);
        if (drag.After is not { } after || Same(after, drag.Start))
            return;
        bool zone = drag.Start.Zone is not null;
        string description = drag.Handle.Part switch
        {
            Part.Ring => L("zone audio : tourner"),
            Part.Side or Part.Radius or Part.LineEnd => L("zone audio : changer la taille"),
            _ => zone ? L("zone audio : déplacer") : L("source sonore : déplacer"),
        };
        state.ChangeAudio(drag.Start, after, description);
    }

    // --- Drawing ---

    private void Draw(Vector2 mouse, AudioSelection shown)
    {
        if (!TryProject(_pivot, out var center))
            return;
        var draw = ImGui.GetBackgroundDrawList();
        draw.PushClipRect(_origin, _origin + _size, true);
        if (shown.Zone is { } zone)
        {
            uint ring = Color(new Handle(Part.Ring), RingColor);
            for (int i = 0; i < RingSegments; i++)
            {
                if (TryProject(RingPoint(_pivot, i), out var s0) && TryProject(RingPoint(_pivot, i + 1), out var s1))
                {
                    draw.AddLine(s0, s1, 0x80000000, 4f);
                    draw.AddLine(s0, s1, ring, 2f);
                }
            }
        }
        for (int a = 0; a < 3; a++)
        {
            if (!TryProject(Tip(_pivot, a), out var tip))
                continue;
            uint color = Color(new Handle(Part.Axis, a), AxisColors[a]);
            draw.AddLine(center, tip, 0x80000000, 5f);
            draw.AddLine(center, tip, color, 2.5f);
            var along = Vector2.Distance(center, tip) > 1f ? Vector2.Normalize(tip - center) : -Vector2.UnitY;
            var across = new Vector2(-along.Y, along.X);
            draw.AddTriangleFilled(tip + along * 12f, tip + across * 6f, tip - across * 6f, color);
        }
        if (shown.Zone is { } sized)
        {
            foreach (var (handle, point, _) in SizeHandles(sized))
            {
                if (!TryProject(point, out var at))
                    continue;
                var baseColor = handle.Part == Part.Side ? AxisColors[handle.Axis] : SideColor;
                draw.AddCircleFilled(at, 6.5f, 0xC0000000);
                draw.AddCircleFilled(at, 5f, Color(handle, baseColor));
            }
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
