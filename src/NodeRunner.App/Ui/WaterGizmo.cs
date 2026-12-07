using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Water;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// Water tool in the 3D view: outlines of the water surfaces (or calm zones, or zones of waves) around the camera, a
// click picks one; on the chosen one, a dot in the middle moves it flat, an arrow moves a surface up or down, a dot on
// each side pulls that side. The sides go by the game's 2 m steps; Ctrl = steps for the height; Escape cancels.
internal sealed class WaterGizmo(AppState state)
{
    private const float HoverDistance = 10f;   // Pixels.
    private const float ArrowPixels = 80f;
    private const float ShownDistance = 2500f; // Metres from the camera.
    private const int MaxShown = 1500;

    private enum Part { None, Center, Height, West, East, South, North }

    private sealed class Drag
    {
        public required Part Part;
        public required WaterRef Item;
        public required WaterArea Before;
        public required Vector3 Pivot;
        public Vector3 StartHit;
        public float StartParameter;
        public WaterArea After;
        public string Feedback = "";
    }

    private Drag? _drag;

    // Rectangle being drawn (water tool adding): its first corner, on the plane at Height.
    private (Vector3 Start, Vector3 End)? _drawing;
    private Part _hovered;
    private WaterRef? _hoveredItem;

    // Per frame.
    private Matrix4x4 _viewProjection;
    private Vector2 _origin, _size;
    private Vector3 _rayOrigin, _rayDirection;
    private float _unit;

    public bool IsHovered => _hovered != Part.None;

    public bool IsDragging => _drag is not null || _drawing is not null;

    public void Update(bool blocked)
    {
        _hovered = Part.None;
        _hoveredItem = null;
        if (state.Tool != TransformTool.Water || !state.CanEditWater || state.World.Water is not { } water)
        {
            _drag = null;
            _drawing = null;
            state.WaterDrawing = false;
            return;
        }
        if (state.SelectedWater is { } chosen && (chosen.Kind != state.WaterPickKind || state.WaterAreaOf(chosen) is null))
            state.SelectedWater = null;
        if (!SetUpFrame())
            return;

        var selected = state.SelectedWater is { } item && state.WaterAreaOf(item) is { } area ? (item, area) : ((WaterRef, WaterArea)?)null;
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (state.WaterDrawing)
        {
            UpdateDrawing(water, blocked, mouse);
            Draw(water, mouse);
            return;
        }
        _drawing = null;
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
            if (selected is { } s)
                _hovered = FindHovered(mouse, s.Item2, Height(water, s.Item2));
            if (_hovered == Part.None)
                _hoveredItem = state.PickWater(_rayOrigin, _rayDirection, state.WaterPickKind);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                if (_hovered != Part.None && selected is { } on)
                    BeginDrag(_hovered, on.Item1, on.Item2, Height(water, on.Item2));
                else
                    state.SelectedWater = _hoveredItem;
            }
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) && !io.WantCaptureKeyboard)
                state.SelectedWater = null;
        }
        if (_drag is not null || IsHovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Draw(water, mouse);
    }

    private float Height(WaterMap water, WaterArea area) =>
        area.Kind == WaterKind.Surface ? area.Z : AppState.WaterZoneHeight(water, area);

    // --- Frame ---

    private bool SetUpFrame()
    {
        var (position, size) = DockLayout.SceneArea;
        _origin = new Vector2(MathF.Round(position.X), MathF.Round(position.Y));
        _size = new Vector2(MathF.Max(1f, MathF.Round(size.X)), MathF.Max(1f, MathF.Round(size.Y)));
        var camera = state.Camera;
        _viewProjection = camera.ViewProjection(_size.X / _size.Y);
        if (!Matrix4x4.Invert(_viewProjection, out var inverse))
            return false;
        var mouse = ImGui.GetIO().MousePos;
        var ndc = new Vector2((mouse.X - _origin.X) / _size.X * 2f - 1f, 1f - (mouse.Y - _origin.Y) / _size.Y * 2f);
        var near = Vector4.Transform(new Vector4(ndc, 1f, 1f), inverse);
        _rayOrigin = camera.Position;
        _rayDirection = Vector3.Normalize(new Vector3(near.X, near.Y, near.Z) / near.W - camera.Position);
        return true;
    }

    // Size of a pixel (metres) at a point.
    private float UnitAt(Vector3 point)
    {
        var camera = state.Camera;
        float depth = MathF.Max(Vector3.Dot(point - camera.Position, camera.Forward), camera.NearPlane * 2f);
        return 2f * depth * MathF.Tan(camera.FieldOfView * 0.5f) / _size.Y;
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
        screen = ToScreen(clip);
        return true;
    }

    private Vector2 ToScreen(Vector4 clip) =>
        _origin + new Vector2((clip.X / clip.W * 0.5f + 0.5f) * _size.X, (0.5f - clip.Y / clip.W * 0.5f) * _size.Y);

    // A segment cut where it passes behind the camera.
    private bool TryProjectSegment(Vector3 a, Vector3 b, out Vector2 sa, out Vector2 sb)
    {
        const float Near = 0.05f;
        var ca = Vector4.Transform(new Vector4(a, 1f), _viewProjection);
        var cb = Vector4.Transform(new Vector4(b, 1f), _viewProjection);
        sa = sb = default;
        if (ca.W < Near && cb.W < Near)
            return false;
        if (ca.W < Near)
            ca = Vector4.Lerp(ca, cb, (Near - ca.W) / (cb.W - ca.W));
        else if (cb.W < Near)
            cb = Vector4.Lerp(cb, ca, (Near - cb.W) / (ca.W - cb.W));
        sa = ToScreen(ca);
        sb = ToScreen(cb);
        return true;
    }

    // --- Handles ---

    private static Vector3 SidePoint(WaterArea a, Part part, float z) => part switch
    {
        Part.West => new Vector3(a.MinX, a.Center.Y, z),
        Part.East => new Vector3(a.MaxX, a.Center.Y, z),
        Part.South => new Vector3(a.Center.X, a.MinY, z),
        _ => new Vector3(a.Center.X, a.MaxY, z),
    };

    private static readonly Part[] Sides = [Part.West, Part.East, Part.South, Part.North];

    private Vector3 HeightTip(Vector3 center) => center + Vector3.UnitZ * (ArrowPixels * UnitAt(center));

    private Part FindHovered(Vector2 mouse, WaterArea area, float z)
    {
        var center3 = new Vector3(area.Center, z);
        if (!TryProject(center3, out var center))
            return Part.None;
        if (Vector2.Distance(mouse, center) < 9f)
            return Part.Center;
        if (area.Kind == WaterKind.Surface && TryProject(HeightTip(center3), out var tip)
            && GizmoMath.DistanceToSegment(mouse, center, tip) < HoverDistance)
            return Part.Height;
        foreach (var side in Sides)
        {
            if (TryProject(SidePoint(area, side, z), out var at) && Vector2.Distance(mouse, at) < 9f)
                return side;
        }
        return Part.None;
    }

    // --- Dragging ---

    private void BeginDrag(Part part, WaterRef item, WaterArea area, float z)
    {
        var pivot = part is Part.Center or Part.Height ? new Vector3(area.Center, z) : SidePoint(area, part, z);
        var drag = new Drag { Part = part, Item = item, Before = area, After = area, Pivot = pivot };
        if (part == Part.Height)
        {
            if (GizmoMath.ClosestAxisParameter(pivot, Vector3.UnitZ, _rayOrigin, _rayDirection) is not { } t)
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
        var a = drag.Before;
        if (drag.Part == Part.Height)
        {
            if (GizmoMath.ClosestAxisParameter(drag.Pivot, Vector3.UnitZ, _rayOrigin, _rayDirection) is not { } t)
                return;
            float rise = t - drag.StartParameter;
            rise = snap ? GizmoMath.Snap(rise, MathF.Max(state.Settings.SnapMove, 0.01f)) : MathF.Round(rise * 100f) / 100f;
            drag.After = a with { Z = a.Z + rise };
            drag.Feedback = L($"Hauteur {drag.After.Z:0.00} m ({rise:+0.00;-0.00} m)");
            return;
        }
        if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drag.Pivot, Vector3.UnitZ) is not { } hit)
            return;
        var delta = hit - drag.StartHit;
        float dx = MathF.Round(delta.X / 2f) * 2f, dy = MathF.Round(delta.Y / 2f) * 2f;
        drag.After = drag.Part switch
        {
            Part.Center => a.Moved(new Vector3(dx, dy, 0f)),
            Part.West => a with { MinX = MathF.Min(a.MinX + dx, a.MaxX - 2f) },
            Part.East => a with { MaxX = MathF.Max(a.MaxX + dx, a.MinX + 2f) },
            Part.South => a with { MinY = MathF.Min(a.MinY + dy, a.MaxY - 2f) },
            _ => a with { MaxY = MathF.Max(a.MaxY + dy, a.MinY + 2f) },
        };
        drag.After = drag.After.Snapped();
        var after = drag.After;
        drag.Feedback = drag.Part == Part.Center
            ? L($"Déplacement {after.MinX - a.MinX:+0;-0;0} m, {after.MinY - a.MinY:+0;-0;0} m")
            : L($"Taille {after.MaxX - after.MinX:0} x {after.MaxY - after.MinY:0} m");
    }

    private void EndDrag(Drag drag)
    {
        _drag = null;
        if (drag.After == drag.Before)
            return;
        string description = drag.Part switch
        {
            Part.Center => L("eau : déplacer"),
            Part.Height => L("eau : changer la hauteur"),
            _ => L("eau : tirer un bord"),
        };
        state.ChangeWater(drag.Item, drag.Before, drag.After, description);
    }

    // --- Adding: a rectangle dragged on the plane of the water under the mouse ---

    private void UpdateDrawing(WaterMap water, bool blocked, Vector2 mouse)
    {
        var io = ImGui.GetIO();
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) && !io.WantCaptureKeyboard)
        {
            _drawing = null;
            state.WaterDrawing = false;
            return;
        }
        ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        if (_drawing is { } drawing)
        {
            if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, drawing.Start, Vector3.UnitZ) is { } hit)
                _drawing = drawing with { End = hit };
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _drawing = null;
                if (DrawnArea(drawing.Start, drawing.End) is { } area)
                    state.AddWater(area);
            }
            return;
        }
        if (blocked || io.WantCaptureMouse || !Inside(mouse) || !ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            return;
        // On the water surface under the mouse, otherwise at the sea's height.
        float z = state.PickWater(_rayOrigin, _rayDirection, WaterKind.Surface) is { } under && state.WaterAreaOf(under) is { } surface
            ? surface.Z
            : water.OceanHeight;
        if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, new Vector3(0f, 0f, z), Vector3.UnitZ) is { } start)
            _drawing = (start, start);
    }

    // The new item for a dragged rectangle; null when too small (a simple click).
    private WaterArea? DrawnArea(Vector3 start, Vector3 end)
    {
        if (MathF.Abs(end.X - start.X) < 1f || MathF.Abs(end.Y - start.Y) < 1f)
            return null;
        var kind = state.WaterPickKind;
        var area = new WaterArea(kind, MathF.Min(start.X, end.X), MathF.Max(start.X, end.X), MathF.Min(start.Y, end.Y), MathF.Max(start.Y, end.Y));
        // Usual values of the game's files.
        area = kind switch
        {
            WaterKind.Surface => area with { Z = MathF.Round(start.Z * 100f) / 100f, Alpha1 = 26, Alpha2 = 26, Alpha3 = 26, Alpha4 = 26 },
            WaterKind.Calm => area with { Dampening = 0.05f },
            _ => area with { Amplitude = 1.3f, Direction = Vector2.UnitX },
        };
        return area.Snapped();
    }

    // --- Drawing ---

    private static readonly Vector4 SurfaceColor = new(0.3f, 0.75f, 1f, 0.75f);
    private static readonly Vector4 CalmColor = new(0.35f, 0.9f, 0.55f, 0.75f);
    private static readonly Vector4 WavesColor = new(1f, 0.6f, 0.25f, 0.75f);
    private static readonly Vector4 ChangedColor = new(1f, 0.85f, 0.3f, 0.9f);

    private string _feedback = "";

    private void Draw(WaterMap water, Vector2 mouse)
    {
        var draw = ImGui.GetBackgroundDrawList();
        draw.PushClipRect(_origin, _origin + _size, true);
        var kind = state.WaterPickKind;
        var baseColor = kind switch { WaterKind.Calm => CalmColor, WaterKind.Waves => WavesColor, _ => SurfaceColor };
        var camera = new Vector2(state.Camera.Position.X, state.Camera.Position.Y);
        int shown = 0;
        foreach (var (item, area) in water.Areas(state.WaterEdits))
        {
            if (item.Kind != kind || item == state.SelectedWater || item == _drag?.Item)
                continue;
            var nearest = Vector2.Clamp(camera, area.Min, area.Max);
            if (Vector2.Distance(nearest, camera) > ShownDistance || ++shown > MaxShown)
                continue;
            bool hovered = item == _hoveredItem;
            var color = state.IsWaterChanged(item) ? ChangedColor : baseColor;
            if (hovered)
                color = Vector4.Lerp(color, Vector4.One, 0.5f) with { W = 1f };
            Outline(draw, area, Height(water, area), ImGui.GetColorU32(color), hovered ? 2.5f : 1.2f);
        }

        _feedback = "";
        if (_drawing is { } drawing && DrawnArea(drawing.Start, drawing.End) is { } drawn)
        {
            Outline(draw, drawn, drawing.Start.Z, ImGui.GetColorU32(UiTheme.Accent), 2.5f);
            _feedback = L($"Taille {drawn.MaxX - drawn.MinX:0} x {drawn.MaxY - drawn.MinY:0} m, hauteur {drawing.Start.Z:0.00} m");
        }
        else if (_drag is { } drag)
        {
            Outline(draw, drag.Before, Height(water, drag.Before), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.35f)), 1.2f);
            float z = drag.After.Kind == WaterKind.Surface ? drag.After.Z : Height(water, drag.Before);
            Outline(draw, drag.After, z, ImGui.GetColorU32(UiTheme.Accent), 2.5f);
            DrawHandles(draw, drag.After, z);
        }
        else if (state.SelectedWater is { } selected && state.WaterAreaOf(selected) is { } area)
        {
            float z = Height(water, area);
            Outline(draw, area, z, ImGui.GetColorU32(UiTheme.Accent), 2.5f);
            DrawHandles(draw, area, z);
        }
        draw.PopClipRect();

        string text = _drawing is not null ? _feedback : _drag?.Feedback ?? "";
        if (text.Length > 0)
        {
            var at = mouse + new Vector2(16f, 12f);
            var pad = new Vector2(6f, 3f);
            var fore = ImGui.GetForegroundDrawList();
            fore.AddRectFilled(at - pad, at + ImGui.CalcTextSize(text) + pad, 0xD0101010, 4f);
            fore.AddText(at, 0xFFFFFFFF, text);
        }
    }

    // The outline of an area seen from above at height z: its rectangle, or the triangle left of a surface whose corner is cut.
    private void Outline(ImDrawListPtr draw, WaterArea area, float z, uint color, float thickness)
    {
        var sw = new Vector3(area.MinX, area.MinY, z);
        var se = new Vector3(area.MaxX, area.MinY, z);
        var nw = new Vector3(area.MinX, area.MaxY, z);
        var ne = new Vector3(area.MaxX, area.MaxY, z);
        Vector3[] corners = area.Kind != WaterKind.Surface ? [sw, se, ne, nw] : area.Shape switch
        {
            WaterQuadShape.WithoutNorthEast => [sw, se, nw],
            WaterQuadShape.WithoutSouthEast => [sw, ne, nw],
            WaterQuadShape.WithoutSouthWest => [se, ne, nw],
            WaterQuadShape.WithoutNorthWest => [sw, se, ne],
            _ => [sw, se, ne, nw],
        };
        for (int i = 0; i < corners.Length; i++)
        {
            if (TryProjectSegment(corners[i], corners[(i + 1) % corners.Length], out var a, out var b))
                draw.AddLine(a, b, color, thickness);
        }
    }

    private void DrawHandles(ImDrawListPtr draw, WaterArea area, float z)
    {
        var center3 = new Vector3(area.Center, z);
        if (!TryProject(center3, out var center))
            return;
        if (area.Kind == WaterKind.Surface && TryProject(HeightTip(center3), out var tip))
        {
            uint color = Color(Part.Height, UiTheme.AxisZ);
            draw.AddLine(center, tip, 0x80000000, 5f);
            draw.AddLine(center, tip, color, 2.5f);
            var along = Vector2.Distance(center, tip) > 1f ? Vector2.Normalize(tip - center) : -Vector2.UnitY;
            var across = new Vector2(-along.Y, along.X);
            draw.AddTriangleFilled(tip + along * 12f, tip + across * 6f, tip - across * 6f, color);
        }
        foreach (var side in Sides)
        {
            if (!TryProject(SidePoint(area, side, z), out var at))
                continue;
            draw.AddCircleFilled(at, 6.5f, 0xC0000000);
            draw.AddCircleFilled(at, 5f, Color(side, new Vector4(1f, 1f, 1f, 1f)));
        }
        draw.AddCircleFilled(center, 7.5f, 0xC0000000);
        draw.AddCircleFilled(center, 6f, Color(Part.Center, UiTheme.Accent));
    }

    private uint Color(Part part, Vector4 baseColor)
    {
        bool active = _drag?.Part == part || _hovered == part;
        var color = active ? Vector4.Lerp(baseColor, Vector4.One, 0.5f) with { W = 1f } : baseColor with { W = 1f };
        if (_drag is not null && !active)
            color.W = 0.35f;
        return ImGui.GetColorU32(color);
    }
}
