using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Paths;
using NodeRunner.App.World;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// 3D handles on the selected objects, drawn over the 3D view (behind the panels): arrows and planes to move them,
// rings to turn them, cubes to scale them. A selected road node can only be moved; a box occluder turns only around
// the vertical axis and each of its sides is resized on its own.
internal sealed class TransformGizmo(AppState state)
{
    private const float LengthPixels = 110f;   // Length of an arrow on the screen, whatever the distance.
    private const float RingRatio = 0.85f;     // Ring radius, relative to the arrow length.
    private const float HoverDistance = 7f;    // Pixels.
    private const int RingSegments = 72;
    // Ctrl steps (Edition settings).
    private float MoveStep => MathF.Max(state.Settings.SnapMove, 0.01f);
    private float RotateStep => MathF.Max(state.Settings.SnapRotate, 0.1f);
    private float ScaleStep => MathF.Max(state.Settings.SnapScale, 0.001f);
    private const float MinScale = 0.01f;
    private const float MinBoxSide = 0.25f;     // Metres: the precision of a box occluder in the game's files.
    private float BoxSizeStep => MoveStep;
    private const float MinSpotSide = 0.5f;
    private const float MinZoneSide = 0.5f;

    private enum Kind { None, Axis, Plane, Ring, ScaleAxis, ScaleUniform }

    // A handle: its kind and its axis (for a plane, the axis perpendicular to it).
    private readonly record struct Handle(Kind Kind, int Axis = 0);

    private sealed class Drag
    {
        public required MapEntity[] Entities;   // The main one last; empty for a road node.
        public PathNode[] Nodes = [];       // Road nodes moved together, the main one last.
        public NodeRunner.Data.Scenarios.ScenarioPoint? Scenario;
        public NodeRunner.Data.Scenarios.ScenarioValues? ScenarioStart;
        public Vector3[] NodeStarts = [];
        public OccluderSelection? Occluder;
        public OccluderBox? BoxStart;
        public CarGeneratorSelection? Spot;
        public CarGenerator? SpotStart;
        public TimecycleSelection? Zone;
        public TimecycleModifier? ZoneStart;
        public LodLightSelection? Light;
        public LodLightValues? LightStart;
        public required TransformTool Tool;
        public required Handle Handle;
        public required Placement[] Starts;
        public required Vector3 StartPivot;
        public required Vector2 StartMouse;
        public MapEntity Main => Entities[^1];
        public bool IsGroup => Entities.Length > 1;
        public float StartParameter;       // Move along an axis: position of the grabbed point on the axis.
        public Vector3 StartHit;           // Move in a plane: grabbed point in the plane.
        public float StartAngle;           // Turn: angle of the grabbed point on the ring.
        public float LastAngle;            // Turn, by following the mouse in the plane: last angle (to count whole turns).
        public float Angle;                // Turn: angle so far (radians).
        public bool FollowTangent;         // Turn, ring seen edge-on: the mouse slides along the ring instead.
        public Vector2 ScreenDirection;    // Turn (edge-on ring) or scale: direction of the drag on the screen.
        public float ScreenLength;         // Scale: length of the handle on the screen.
        public Vector3? LastDelta;         // Move following the ground: last move asked (the ground is looked up again only when it changes).
        public string Feedback = "";
        // Shift held while moving: box points of the moved objects (as at the start) and of the objects around.
        public Vector3[]? SnapSources;
        public Vector3[]? SnapTargets;
        public int SnapSource = -1;        // The point of the moved objects that sticks, chosen when Shift is pressed.
        public Vector3? SnapTarget;        // The point it sticks to.
        public bool Snapped;
    }

    private const float SnapPixels = 16f;
    private const float SnapRadius = 60f;      // Metres around the objects for the points to stick to.
    private const int MaxSnapObjects = 400;

    private Drag? _drag;
    private Handle _hovered;

    // Per frame.
    private Matrix4x4 _viewProjection;
    private Vector2 _origin, _size;
    private Vector3 _cameraPosition, _viewDirection, _rayOrigin, _rayDirection, _pivot;
    private float _length;                  // World length of an arrow at the object's distance.
    private readonly Vector3[] _axes = new Vector3[3];
    private bool _boxMode;                  // A box occluder or a parking spot: Z ring only, sides resized one by one.
    private bool _spotMode;                 // A parking spot: no height.

    private static readonly Vector4[] AxisColors = [UiTheme.AxisX, UiTheme.AxisY, UiTheme.AxisZ];
    private static readonly string[] AxisNames = ["X", "Y", "Z"];

    public bool IsHovered => _hovered.Kind != Kind.None;

    public bool IsDragging => _drag is not null;

    // Handles input and draws the handles.
    public void Update(bool blocked)
    {
        _hovered = default;
        var entities = state.EditableSelection;
        var nodes = entities.Count == 0 && state.World.PathNetwork is not null ? state.SelectedPathNodes : [];
        var node = nodes.Count > 0 ? nodes[^1] : null;
        var occluder = entities.Count == 0 && node is null && state.SelectedOccluder is { Box: not null } selected ? selected : null;
        var spot = entities.Count == 0 && node is null && occluder is null && state.SelectedCarGenerator is { } selectedSpot ? selectedSpot : null;
        var zone = entities.Count == 0 && node is null && occluder is null && spot is null && state.SelectedTimecycle is { } selectedZone ? selectedZone : null;
        var light = entities.Count == 0 && node is null && occluder is null && spot is null && zone is null && state.SelectedLodLight is { } selectedLight ? selectedLight : null;
        var scenario = entities.Count == 0 && node is null && occluder is null && spot is null && zone is null && light is null ? state.SelectedScenario : null;
        var tool = state.Tool;
        if (_drag is { } current && (!current.Entities.SequenceEqual(entities) || !current.Nodes.SequenceEqual(nodes) || current.Occluder != occluder || current.Spot != spot
                                     || current.Zone != zone || current.Light != light || current.Scenario != scenario || current.Tool != tool))
            EndDrag(commit: current.Entities.SequenceEqual(entities) && current.Nodes.SequenceEqual(nodes) && current.Occluder == occluder && current.Spot == spot
                            && current.Zone == zone && current.Light == light && current.Scenario == scenario);

        _spotMode = spot is not null;
        _boxMode = occluder is not null || _spotMode || zone is not null;
        if (tool is TransformTool.Collision or TransformTool.NavMesh or TransformTool.Grass or TransformTool.Water)
            return;
        if (node is not null)
        {
            var pivot = nodes.Count == 1 ? node.Position : GroupTransform.Pivot(nodes.Select(n => n.Position));
            if (tool != TransformTool.Move || !SetUpFrame(pivot, null, tool))
                return;
        }
        else if (occluder?.Box is { } box)
        {
            if (tool == TransformTool.Select || !SetUpFrame(box.Center, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, box.Angle), tool))
                return;
        }
        else if (scenario is not null)
        {
            // A point: moved only (its heading is set in Properties).
            if (tool != TransformTool.Move || !SetUpFrame(scenario.Position, null, tool))
                return;
        }
        else if (light?.Light is { } shownLight)
        {
            // A point: moved only.
            if (tool != TransformTool.Move || !SetUpFrame(shownLight.Position, null, tool))
                return;
        }
        else if (zone?.Zone is { } shownZone)
        {
            // Boxes along the world axes in the game's files: moved and resized, never turned.
            if (tool is TransformTool.Select or TransformTool.Rotate || !SetUpFrame(shownZone.Center, Quaternion.Identity, tool))
                return;
        }
        else if (spot?.Spot is { } parked)
        {
            if (tool == TransformTool.Select || !SetUpFrame(parked.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, parked.Angle), tool))
                return;
        }
        else if (entities.Count == 0 || tool == TransformTool.Select || (tool == TransformTool.Scale && entities.Any(e => e.IsInterior)))
            return;
        else if (!SetUpFrame(entities.Count == 1 ? entities[0].Position : GroupTransform.Pivot(entities.Select(e => e.Position)),
                entities.Count == 1 ? entities[0].Orientation : null, tool))
            return;

        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (_drag is { } drag)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            {
                RestoreStart(drag);
                _drag = null;
            }
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                EndDrag(commit: true);
            else
                UpdateDrag(drag, mouse, io.KeyCtrl, io.KeyShift);
        }
        else if (!blocked && !io.WantCaptureMouse && InsideScene(mouse))
        {
            _hovered = FindHovered(tool, mouse);
            if (_hovered.Kind != Kind.None && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                BeginDrag(entities, nodes, occluder, spot, zone, light, scenario, tool, _hovered, mouse);
        }

        if (_drag is not null || _hovered.Kind != Kind.None)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);        Draw(tool, mouse);
    }

    // --- Frame set-up: camera, projection, mouse ray, size of the handles ---

    // scaleOrientation: the axes of the scale handles (one object or a box occluder), world axes otherwise.
    private bool SetUpFrame(Vector3 pivot, Quaternion? scaleOrientation, TransformTool tool)
    {
        // Same whole-pixel rectangle as the 3D image (MainForm.SceneViewport).
        var (position, size) = DockLayout.SceneArea;
        _origin = new Vector2(MathF.Round(position.X), MathF.Round(position.Y));
        _size = new Vector2(MathF.Max(1f, MathF.Round(size.X)), MathF.Max(1f, MathF.Round(size.Y)));

        var camera = state.Camera;
        _cameraPosition = camera.Position;
        _viewDirection = camera.Forward;
        _viewProjection = camera.ViewProjection(_size.X / _size.Y);
        _pivot = pivot;

        float depth = Vector3.Dot(_pivot - _cameraPosition, _viewDirection);
        if (depth < camera.NearPlane * 2f || !Matrix4x4.Invert(_viewProjection, out var inverse))
            return false;
        _length = LengthPixels * 2f * depth * MathF.Tan(camera.FieldOfView * 0.5f) / _size.Y;

        if (tool == TransformTool.Scale && scaleOrientation is { } orientation)
        {
            _axes[0] = Vector3.Transform(Vector3.UnitX, orientation);
            _axes[1] = Vector3.Transform(Vector3.UnitY, orientation);
            _axes[2] = Vector3.Transform(Vector3.UnitZ, orientation);
        }
        else
        {
            _axes[0] = Vector3.UnitX;
            _axes[1] = Vector3.UnitY;
            _axes[2] = Vector3.UnitZ;
        }

        // Mouse ray: from the camera through the mouse on the near plane (depth 1 with the reversed-Z projection).
        var mouse = ImGui.GetIO().MousePos;
        var ndc = new Vector2((mouse.X - _origin.X) / _size.X * 2f - 1f, 1f - (mouse.Y - _origin.Y) / _size.Y * 2f);
        var near = Vector4.Transform(new Vector4(ndc, 1f, 1f), inverse);
        _rayOrigin = _cameraPosition;
        _rayDirection = Vector3.Normalize(new Vector3(near.X, near.Y, near.Z) / near.W - _cameraPosition);
        return true;
    }

    private bool InsideScene(Vector2 p) =>
        p.X >= _origin.X && p.Y >= _origin.Y && p.X < _origin.X + _size.X && p.Y < _origin.Y + _size.Y;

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

    // An axis pointing (almost) at the camera is hidden: it would be a dot, and dragging along it would jump.
    private bool AxisUsable(int axis) => MathF.Abs(Vector3.Dot(_axes[axis], _viewDirection)) < 0.97f;

    private bool PlaneUsable(int normal) => MathF.Abs(Vector3.Dot(_axes[normal], _viewDirection)) > 0.2f;

    private (Vector3 U, Vector3 V) PlaneAxes(int normal) => (_axes[(normal + 1) % 3], _axes[(normal + 2) % 3]);

    private Vector3[] PlaneCorners(int normal)
    {
        var (u, v) = PlaneAxes(normal);
        float a = 0.22f * _length, b = 0.42f * _length;
        return [_pivot + u * a + v * a, _pivot + u * b + v * a, _pivot + u * b + v * b, _pivot + u * a + v * b];
    }

    private Vector3 RingPoint(int axis, float angle)
    {
        var (u, v) = GizmoMath.PlaneBasis(_axes[axis]);
        return _pivot + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * (_length * RingRatio);
    }

    private bool FacesCamera(Vector3 point) => Vector3.Dot(point - _pivot, _cameraPosition - _pivot) > -0.05f * _length;

    // --- Hovering ---

    private Handle FindHovered(TransformTool tool, Vector2 mouse)
    {
        if (!TryProject(_pivot, out var center))
            return default;
        return tool switch
        {
            TransformTool.Move => FindMoveHandle(mouse, center),
            TransformTool.Rotate => FindRing(mouse),
            TransformTool.Scale => FindScaleHandle(mouse, center),
            _ => default,
        };
    }

    private Handle FindMoveHandle(Vector2 mouse, Vector2 center)
    {
        var best = default(Handle);
        float bestDistance = HoverDistance;
        for (int a = 0; a < 3; a++)
        {
            if (!AxisUsable(a) || !TryProject(_pivot + _axes[a] * _length, out var tip))
                continue;
            float distance = GizmoMath.DistanceToSegment(mouse, center, tip + Vector2.Normalize(tip - center) * 12f);
            if (distance < bestDistance)
                (best, bestDistance) = (new Handle(Kind.Axis, a), distance);
        }
        if (best.Kind != Kind.None)
            return best;

        for (int n = 0; n < 3; n++)
        {
            if (!PlaneUsable(n) || !TryProjectAll(PlaneCorners(n), out var c))
                continue;
            if (GizmoMath.InsideQuad(mouse, c[0], c[1], c[2], c[3]))
                return new Handle(Kind.Plane, n);
        }
        return default;
    }

    private Handle FindRing(Vector2 mouse)
    {
        var best = default(Handle);
        float bestDistance = HoverDistance;
        for (int a = _boxMode ? 2 : 0; a < 3; a++)
        {
            for (int i = 0; i < RingSegments; i++)
            {
                var p0 = RingPoint(a, MathF.Tau * i / RingSegments);
                var p1 = RingPoint(a, MathF.Tau * (i + 1) / RingSegments);
                if (!FacesCamera((p0 + p1) * 0.5f) || !TryProject(p0, out var s0) || !TryProject(p1, out var s1))
                    continue;
                float distance = GizmoMath.DistanceToSegment(mouse, s0, s1);
                if (distance < bestDistance)
                    (best, bestDistance) = (new Handle(Kind.Ring, a), distance);
            }
        }
        return best;
    }

    private Handle FindScaleHandle(Vector2 mouse, Vector2 center)
    {
        if (Vector2.Distance(mouse, center) < 9f)
            return new Handle(Kind.ScaleUniform);
        var best = default(Handle);
        float bestDistance = HoverDistance + 2f;
        for (int a = 0; a < (_spotMode ? 2 : 3); a++)
        {
            if (!AxisUsable(a) || !TryProject(_pivot + _axes[a] * _length, out var tip))
                continue;
            float distance = GizmoMath.DistanceToSegment(mouse, center, tip);
            if (distance < bestDistance)
                (best, bestDistance) = (new Handle(Kind.ScaleAxis, a), distance);
        }
        return best;
    }

    private bool TryProjectAll(Vector3[] points, out Vector2[] screen)
    {
        screen = new Vector2[points.Length];
        for (int i = 0; i < points.Length; i++)
            if (!TryProject(points[i], out screen[i]))
                return false;
        return true;
    }

    // --- Dragging ---

    private void BeginDrag(IReadOnlyList<MapEntity> entities, IReadOnlyList<PathNode> nodes, OccluderSelection? occluder, CarGeneratorSelection? spot,
        TimecycleSelection? zone, LodLightSelection? light, NodeRunner.Data.Scenarios.ScenarioPoint? scenario, TransformTool tool, Handle handle, Vector2 mouse)
    {
        var drag = new Drag
        {
            Entities = nodes.Count == 0 && occluder is null && spot is null && zone is null && light is null && scenario is null ? [.. entities] : [],
            Scenario = scenario,
            ScenarioStart = scenario?.Values,
            Zone = zone,
            ZoneStart = zone?.Zone,
            Light = light,
            LightStart = light is { Light: not null } l ? LodLightValues.Of(l.Distant, l.Lod, l.Index) : null,
            Nodes = [.. nodes],
            NodeStarts = [.. nodes.Select(n => n.Position)],
            Occluder = occluder,
            BoxStart = occluder?.Box,
            Spot = spot,
            SpotStart = spot?.Spot,
            Tool = tool,
            Handle = handle,
            Starts = [.. entities.Select(Placement.Of)],
            StartPivot = _pivot,
            StartMouse = mouse,
        };
        TryProject(_pivot, out var center);
        switch (handle.Kind)
        {
            case Kind.Axis:
                if (GizmoMath.ClosestAxisParameter(_pivot, _axes[handle.Axis], _rayOrigin, _rayDirection) is not { } t)
                    return;
                drag.StartParameter = t;
                break;
            case Kind.Plane:
                if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, _pivot, _axes[handle.Axis]) is not { } hit)
                    return;
                drag.StartHit = hit;
                break;
            case Kind.Ring:
                var axis = _axes[handle.Axis];
                drag.FollowTangent = MathF.Abs(Vector3.Dot(axis, _viewDirection)) < 0.3f;
                if (!drag.FollowTangent && GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, _pivot, axis) is { } ringHit)
                    drag.StartAngle = drag.LastAngle = GizmoMath.AngleAround(ringHit - _pivot, axis);
                else
                {
                    // Ring seen edge-on: slide the mouse along the ring where it was grabbed.
                    drag.FollowTangent = true;
                    drag.StartAngle = ClosestRingAngle(handle.Axis, mouse);
                    TryProject(RingPoint(handle.Axis, drag.StartAngle), out var s0);
                    TryProject(RingPoint(handle.Axis, drag.StartAngle + 0.05f), out var s1);
                    drag.ScreenDirection = (s1 - s0).LengthSquared() > 1e-6f ? Vector2.Normalize(s1 - s0) : Vector2.UnitX;
                }
                break;
            case Kind.ScaleAxis:
                TryProject(_pivot + _axes[handle.Axis] * _length, out var tip);
                drag.ScreenLength = MathF.Max(20f, Vector2.Distance(center, tip));
                drag.ScreenDirection = Vector2.Normalize(tip - center);
                break;
        }
        _drag = drag;
    }

    private float ClosestRingAngle(int axis, Vector2 mouse)
    {
        float bestAngle = 0f, bestDistance = float.MaxValue;
        for (int i = 0; i < RingSegments; i++)
        {
            float angle = MathF.Tau * i / RingSegments;
            var point = RingPoint(axis, angle);
            if (!TryProject(point, out var screen))
                continue;
            float distance = Vector2.Distance(screen, mouse);
            if (distance < bestDistance)
                (bestAngle, bestDistance) = (angle, distance);
        }
        return bestAngle;
    }

    private void UpdateDrag(Drag drag, Vector2 mouse, bool snap, bool stick = false)
    {
        if (!stick)
            (drag.SnapSource, drag.SnapTarget, drag.Snapped) = (-1, null, false);
        var pivot = drag.StartPivot;
        int a = drag.Handle.Axis;
        switch (drag.Handle.Kind)
        {
            case Kind.Axis:
            {
                if (GizmoMath.ClosestAxisParameter(pivot, _axes[a], _rayOrigin, _rayDirection) is not { } t)
                    return;
                float delta = t - drag.StartParameter;
                if (snap) delta = GizmoMath.Snap(delta, MoveStep);
                var move = _axes[a] * delta;
                if (stick && Stick(drag, move, mouse, _axes[a], null) is { } stuck)
                    (move, delta) = (stuck, Vector3.Dot(stuck, _axes[a]));
                MoveBy(drag, move);
                drag.Feedback = $"{AxisNames[a]}  {delta:+0.00;-0.00;0.00} m" + GroundFeedback(drag) + StickFeedback(drag);
                break;
            }
            case Kind.Plane:
            {
                // Grazing angle: the point in the plane would fly away.
                if (MathF.Abs(Vector3.Dot(_rayDirection, _axes[a])) < 0.03f
                    || GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, pivot, _axes[a]) is not { } hit)
                    return;
                var delta = hit - drag.StartHit;
                if (snap) delta = new Vector3(GizmoMath.Snap(delta.X, MoveStep), GizmoMath.Snap(delta.Y, MoveStep), GizmoMath.Snap(delta.Z, MoveStep));
                if (stick && Stick(drag, delta, mouse, null, _axes[a]) is { } stuck)
                    delta = stuck;
                MoveBy(drag, delta);
                var (u, v) = (( a + 1) % 3, (a + 2) % 3);
                drag.Feedback = $"{AxisNames[u]}  {delta[u]:+0.00;-0.00;0.00} m    {AxisNames[v]}  {delta[v]:+0.00;-0.00;0.00} m" + GroundFeedback(drag) + StickFeedback(drag);
                break;
            }
            case Kind.Ring:
            {
                var axis = _axes[a];
                if (drag.FollowTangent)
                    drag.Angle = Vector2.Dot(mouse - drag.StartMouse, drag.ScreenDirection) / (LengthPixels * RingRatio);
                else if (GizmoMath.IntersectPlane(_rayOrigin, _rayDirection, pivot, axis) is { } hit)
                {
                    float angle = GizmoMath.AngleAround(hit - pivot, axis);
                    drag.Angle += GizmoMath.WrapAngle(angle - drag.LastAngle);
                    drag.LastAngle = angle;
                }
                float degrees = drag.Angle * 180f / MathF.PI;
                if (snap) degrees = GizmoMath.Snap(degrees, RotateStep);
                if (drag.Occluder is { } turned && drag.BoxStart is { } turnedStart)
                    OccluderMaps.SetBox(turned.File, turnedStart with { Angle = turnedStart.Angle + degrees * MathF.PI / 180f });
                if (drag.Spot is { } turnedSpot && drag.SpotStart is { } spotStart)
                {
                    var o = spotStart.Orientation;
                    float c = MathF.Cos(degrees * MathF.PI / 180f), sn = MathF.Sin(degrees * MathF.PI / 180f);
                    turnedSpot.Map.SetCarGenerator(turnedSpot.Index, spotStart with { Orientation = new Vector2(o.X * c - o.Y * sn, o.X * sn + o.Y * c) });
                }
                var turn = Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180f);
                for (int i = 0; i < drag.Entities.Length; i++)
                    GroupTransform.Rotate(drag.Starts[i], pivot, turn).ApplyTo(drag.Entities[i]);
                drag.Feedback = $"{AxisNames[a]}  {degrees:+0.0;-0.0;0.0}°";
                break;
            }
            case Kind.ScaleAxis:
            case Kind.ScaleUniform:
            {
                var moved = mouse - drag.StartMouse;
                float factor = drag.Handle.Kind == Kind.ScaleUniform
                    ? 1f + (moved.X - moved.Y) / (2f * LengthPixels) // Right or up: bigger.
                    : 1f + Vector2.Dot(moved, drag.ScreenDirection) / drag.ScreenLength;
                if (drag.Zone is { } resizedZone && drag.ZoneStart is { } zoneStart)
                {
                    var size = zoneStart.Size;
                    if (drag.Handle.Kind == Kind.ScaleUniform)
                        size *= MathF.Max(0.01f, factor);
                    else
                        size[a] *= MathF.Max(0.01f, factor);
                    if (snap)
                        size = new Vector3(GizmoMath.Snap(size.X, BoxSizeStep), GizmoMath.Snap(size.Y, BoxSizeStep), GizmoMath.Snap(size.Z, BoxSizeStep));
                    size = Vector3.Max(size, new Vector3(MinZoneSide));
                    var middle = zoneStart.Center;
                    resizedZone.Map.SetTimecycleModifier(resizedZone.Index, zoneStart with { BoundsMin = middle - size / 2, BoundsMax = middle + size / 2 });
                    drag.Feedback = L($"Taille  {size.X:0.00} x {size.Y:0.00} x {size.Z:0.00} m");
                    break;
                }
                if (drag.Spot is { } resizedSpot && drag.SpotStart is { } spotSize)
                {
                    float length = spotSize.Length, spotWidth = spotSize.Width;
                    float f = MathF.Max(0.01f, factor);
                    if (drag.Handle.Kind == Kind.ScaleUniform || a == 0) length *= f;
                    if (drag.Handle.Kind == Kind.ScaleUniform || a == 1) spotWidth *= f;
                    if (snap)
                        (length, spotWidth) = (GizmoMath.Snap(length, BoxSizeStep), GizmoMath.Snap(spotWidth, BoxSizeStep));
                    length = MathF.Max(length, MinSpotSide);
                    spotWidth = MathF.Max(spotWidth, MinSpotSide);
                    var forward = spotSize.Length > 1e-4f ? spotSize.Orientation / spotSize.Length : Vector2.UnitX;
                    resizedSpot.Map.SetCarGenerator(resizedSpot.Index, spotSize with { Orientation = forward * length, Width = spotWidth });
                    drag.Feedback = L($"Place  {length:0.00} x {spotWidth:0.00} m");
                    break;
                }
                if (drag.Occluder is { } resized && drag.BoxStart is { } sizeStart)
                {
                    var size = sizeStart.Size;
                    if (drag.Handle.Kind == Kind.ScaleUniform)
                        size *= MathF.Max(0.01f, factor);
                    else
                        size[a] *= MathF.Max(0.01f, factor);
                    if (snap)
                        size = new Vector3(GizmoMath.Snap(size.X, BoxSizeStep), GizmoMath.Snap(size.Y, BoxSizeStep), GizmoMath.Snap(size.Z, BoxSizeStep));
                    size = Vector3.Max(size, new Vector3(MinBoxSide));
                    OccluderMaps.SetBox(resized.File, sizeStart with { Size = size });
                    drag.Feedback = L($"Taille  {size.X:0.00} x {size.Y:0.00} x {size.Z:0.00} m");
                    break;
                }
                bool changeHorizontal = drag.Handle.Kind == Kind.ScaleUniform || a < 2;
                bool changeVertical = drag.Handle.Kind == Kind.ScaleUniform || a == 2;
                if (drag.IsGroup)
                {
                    // The whole group: spacing and sizes multiplied by the same factor.
                    factor = ScaleValue(factor, snap);
                    for (int i = 0; i < drag.Entities.Length; i++)
                        GroupTransform.Scale(drag.Starts[i], pivot, changeHorizontal ? factor : 1f, changeVertical ? factor : 1f).ApplyTo(drag.Entities[i]);
                    string which = drag.Handle.Kind == Kind.ScaleUniform ? "" : changeVertical ? L(" verticale") : L(" horizontale");
                    drag.Feedback = L($"Échelle{which} du groupe  x{factor:0.00}");
                    break;
                }
                var start = drag.Starts[0];
                var entity = drag.Entities[0];
                float horizontal = start.Scale.X, vertical = start.Scale.Z;
                if (changeHorizontal) horizontal = ScaleValue(start.Scale.X * factor, snap);
                if (changeVertical) vertical = ScaleValue(start.Scale.Z * factor, snap);
                entity.SetPlacement(start.Position, start.Orientation, new Vector3(horizontal, horizontal, vertical));
                drag.Feedback = drag.Handle.Kind == Kind.ScaleUniform ? L($"Échelle  {horizontal:0.000} / {vertical:0.000}")
                    : changeVertical ? L($"Échelle verticale  {vertical:0.000}") : L($"Échelle horizontale  {horizontal:0.000}");
                break;
            }
        }
    }

    private bool FollowsGround(Drag drag) =>
        !drag.Snapped && drag.Occluder is null && drag.Spot is null && drag.Zone is null && drag.Light is null && state.Settings.FollowGround
        && (drag.Handle.Kind == Kind.Axis && drag.Handle.Axis < 2 || drag.Handle.Kind == Kind.Plane && drag.Handle.Axis == 2);

    // Shift held: the move that puts the chosen point of the moved objects on the nearest point of another object's
    // box (within SnapPixels on the screen), kept on the handle's axis or plane; null when none is close enough.
    private Vector3? Stick(Drag drag, Vector3 move, Vector2 mouse, Vector3? axis, Vector3? planeNormal)
    {
        drag.Snapped = false;
        drag.SnapTarget = null;
        if (drag.Entities.Length == 0 || state.World.Maps is not { } library)
            return null;
        drag.SnapSources ??= [.. drag.Entities.Select((e, i) => (Box: GroundSnap.LocalBox(library.GetArchetype(e.ArchetypeHash)), Start: drag.Starts[i]))
            .Where(b => b.Box is not null).SelectMany(b => AnchorSnap.Anchors(b.Box!.Value.Min, b.Box!.Value.Max, b.Start.Transform))];
        if (drag.SnapTargets is null)
        {
            var moved = drag.Entities.ToHashSet();
            var center = new Vector2(drag.StartPivot.X, drag.StartPivot.Y);
            drag.SnapTargets = [.. library.EntitiesAround(center, SnapRadius)
                .Where(e => !e.IsDeleted && !moved.Contains(e))
                .OrderBy(e => Vector3.DistanceSquared(e.Position, drag.StartPivot)).Take(MaxSnapObjects)
                .Select(e => (Entity: e, Box: GroundSnap.LocalBox(library.GetArchetype(e.ArchetypeHash))))
                .Where(b => b.Box is not null).SelectMany(b => AnchorSnap.Anchors(b.Box!.Value.Min, b.Box!.Value.Max, b.Entity.Transform))];
        }
        var sources = drag.SnapSources;
        if (sources.Length == 0)
            return null;
        if (drag.SnapSource < 0 || drag.SnapSource >= sources.Length)
        {
            // The point of the moved objects nearest the mouse when Shift is pressed.
            float best = float.MaxValue;
            for (int i = 0; i < sources.Length; i++)
                if (TryProject(sources[i] + move, out var screen) && Vector2.DistanceSquared(screen, mouse) is var d && d < best)
                    (best, drag.SnapSource) = (d, i);
            if (drag.SnapSource < 0)
                return null;
        }
        var source = sources[drag.SnapSource];
        if (!TryProject(source + move, out var moving))
            return null;
        Vector3? target = null;
        float nearest = SnapPixels * SnapPixels;
        foreach (var point in drag.SnapTargets)
        {
            if (!TryProject(point, out var screen))
                continue;
            float d = Vector2.DistanceSquared(screen, moving);
            if (d < nearest)
                (nearest, target) = (d, point);
        }
        if (target is not { } t)
            return null;
        drag.Snapped = true;
        drag.SnapTarget = t;
        return AnchorSnap.Move(source, t, axis, planeNormal);
    }

    // Ctrl held: the step in use, changed in the floating bar (or Settings > Edition).
    private string StepFeedback(Drag drag)
    {
        if (!ImGui.GetIO().KeyCtrl || drag.Snapped)
            return "";
        string step = drag.Handle.Kind switch
        {
            Kind.Ring => SettingsWindow.StepText(RotateStep, "{0}°"),
            Kind.ScaleAxis or Kind.ScaleUniform => SettingsWindow.StepText(ScaleStep, "{0}"),
            _ => SettingsWindow.StepText(MoveStep, "{0} m"),
        };
        return L($"    crans {step}");
    }

    private static string StickFeedback(Drag drag) => drag.Snapped ? L("    accroché") : "";

    // Moves the dragged objects by delta; following the ground, the height of each is then taken from the collision
    // below it.
    private void MoveBy(Drag drag, Vector3 delta)
    {
        bool followGround = FollowsGround(drag);
        if (followGround && drag.LastDelta == delta)
            return;
        drag.LastDelta = delta;
        if (drag.Occluder is { } occluder && drag.BoxStart is { } boxStart)
            OccluderMaps.SetBox(occluder.File, boxStart with { Center = boxStart.Center + delta });
        if (drag.Spot is { } spot && drag.SpotStart is { } spotStart)
            spot.Map.SetCarGenerator(spot.Index, spotStart with { Position = spotStart.Position + delta });
        if (drag.Zone is { } zone && drag.ZoneStart is { } zoneStart)
            zone.Map.SetTimecycleModifier(zone.Index, zoneStart with { BoundsMin = zoneStart.BoundsMin + delta, BoundsMax = zoneStart.BoundsMax + delta });
        if (drag.Light is { } light && drag.LightStart is { } lightStart)
            light.Distant.SetDistantLight(light.Index, lightStart.Light with { Position = lightStart.Light.Position + delta });
        if (drag.Scenario is { } point && drag.ScenarioStart is { } pointStart && state.World.Scenarios is { } scenarios)
        {
            var target = pointStart.Position + delta;
            if (followGround)
                target.Z = state.GroundHeightAt(target with { Z = point.Position.Z }) ?? point.Position.Z;
            scenarios.SetValues(point, pointStart with { Position = target });
        }
        if (state.World.PathNetwork is { } network)
        {
            for (int i = 0; i < drag.Nodes.Length; i++)
            {
                var node = drag.Nodes[i];
                var target = drag.NodeStarts[i] + delta;
                if (followGround)
                    target.Z = state.GroundHeightAt(target with { Z = node.Position.Z }) ?? node.Position.Z;
                network.MoveNode(node, target);
            }
        }
        for (int i = 0; i < drag.Entities.Length; i++)
        {
            var entity = drag.Entities[i];
            var start = drag.Starts[i];
            var target = start.Position + delta;
            if (!followGround)
            {
                entity.SetPlacement(target, start.Orientation, start.Scale);
                continue;
            }
            entity.SetPlacement(target with { Z = entity.Position.Z }, start.Orientation, start.Scale);
            if (state.GroundPosition(entity, state.World.Maps?.GetArchetype(entity.ArchetypeHash)) is { } ground)
                entity.SetPlacement(ground, start.Orientation, start.Scale);
        }
    }

    private string GroundFeedback(Drag drag)
    {
        if (!FollowsGround(drag))
            return "";
        float rise = drag.Nodes is [.., var node] ? node.Position.Z - drag.NodeStarts[^1].Z
            : drag.Scenario is { } point && drag.ScenarioStart is { } pointStart ? point.Position.Z - pointStart.Position.Z
            : drag.Main.Position.Z - drag.Starts[^1].Position.Z;
        return L($"    Z  {rise:+0.00;-0.00;0.00} m (sol)");
    }

    private void RestoreStart(Drag drag)
    {
        if (drag.Occluder is { } occluder && drag.BoxStart is { } boxStart)
            OccluderMaps.SetBox(occluder.File, boxStart);
        if (drag.Spot is { } spot && drag.SpotStart is { } spotStart)
            spot.Map.SetCarGenerator(spot.Index, spotStart);
        if (drag.Zone is { } zone && drag.ZoneStart is { } zoneStart)
            zone.Map.SetTimecycleModifier(zone.Index, zoneStart);
        if (drag.Light is { } light && drag.LightStart is { } lightStart)
            lightStart.ApplyTo(light.Distant, light.Lod, light.Index);
        for (int i = 0; i < drag.Nodes.Length; i++)
            state.World.PathNetwork?.MoveNode(drag.Nodes[i], drag.NodeStarts[i]);
        if (drag.Scenario is { } point && drag.ScenarioStart is { } pointStart)
            state.World.Scenarios?.SetValues(point, pointStart);
        for (int i = 0; i < drag.Entities.Length; i++)
            drag.Starts[i].ApplyTo(drag.Entities[i]);
    }

    private float ScaleValue(float value, bool snap) => MathF.Max(MinScale, snap ? GizmoMath.Snap(value, ScaleStep) : value);

    private void EndDrag(bool commit)
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        if (drag.Light is { } light && drag.LightStart is { } lightStart)
        {
            if (!commit)
            {
                lightStart.ApplyTo(light.Distant, light.Lod, light.Index);
                return;
            }
            var lightEnd = LodLightValues.Of(light.Distant, light.Lod, light.Index);
            if (lightEnd != lightStart)
                state.History.Add(new LodLightEdit(light.Distant, light.Lod, light.Index, lightStart, lightEnd, L($"Déplacer la lumière LOD {light.Index}")));
            return;
        }
        if (drag.Zone is { } zone && drag.ZoneStart is { } zoneStart)
        {
            if (!commit)
            {
                zone.Map.SetTimecycleModifier(zone.Index, zoneStart);
                return;
            }
            if (zone.Zone is { } zoneEnd && zoneEnd != zoneStart)
            {
                string zoneVerb = drag.Tool == TransformTool.Scale ? L("Redimensionner") : L("Déplacer");
                state.History.Add(new TimecycleEdit(zone.Map, zone.Index, zoneStart, zoneEnd, L($"{zoneVerb} la zone de timecycle {zone.Index}")));
            }
            return;
        }
        if (drag.Spot is { } spot && drag.SpotStart is { } spotStart)
        {
            if (!commit)
            {
                spot.Map.SetCarGenerator(spot.Index, spotStart);
                return;
            }
            if (spot.Spot is { } spotEnd && spotEnd != spotStart)
            {
                string spotVerb = drag.Tool switch { TransformTool.Rotate => L("Tourner"), TransformTool.Scale => L("Redimensionner"), _ => L("Déplacer") };
                state.History.Add(new CarGeneratorEdit(spot.Map, spot.Index, spotStart, spotEnd, L($"{spotVerb} la place de véhicule {spot.Index}")));
            }
            return;
        }
        if (drag.Occluder is { } occluder && drag.BoxStart is { } boxStart)
        {
            if (!commit)
            {
                OccluderMaps.SetBox(occluder.File, boxStart);
                return;
            }
            if (occluder.File.Boxes[occluder.Index] == boxStart)
                return;
            // Kept as the game's file will store it.
            var end = occluder.File.Boxes[occluder.Index].Quantized();
            OccluderMaps.SetBox(occluder.File, end);
            if (end != boxStart)
            {
                string boxVerb = drag.Tool switch { TransformTool.Rotate => L("Tourner"), TransformTool.Scale => L("Redimensionner"), _ => L("Déplacer") };
                state.History.Add(new OccluderBoxEdit(occluder.File, boxStart, end, L($"{boxVerb} la boîte d'occlusion {occluder.Index}")));
            }
            return;
        }
        if (drag.Scenario is { } point && drag.ScenarioStart is { } pointStart)
        {
            if (commit && point.Values != pointStart && state.World.Scenarios is { } scenarios)
                state.History.Add(new ScenarioEdit(scenarios, point, pointStart, point.Values, L($"Déplacer le point de scénario {point.Index}")));
            return;
        }
        if (drag.Nodes.Length > 0)
        {
            var nodeEnds = drag.Nodes.Select(n => n.Position).ToArray();
            if (!commit || nodeEnds.SequenceEqual(drag.NodeStarts) || state.World.PathNetwork is not { } network)
                return;
            if (drag.Nodes is [var node])
                state.History.Add(new PathNodeMoveEdit(network, node, drag.NodeStarts[0], node.Position, L($"Déplacer le nœud {node.Id.AreaId}:{node.Id.NodeId}")));
            else
                state.History.Add(new PathNodeGroupMoveEdit(network, drag.Nodes, drag.NodeStarts, nodeEnds, L($"Déplacer {drag.Nodes.Length} nœuds")));
            return;
        }
        var ends = drag.Entities.Select(Placement.Of).ToArray();
        if (!commit || ends.SequenceEqual(drag.Starts))
            return;
        string name = drag.IsGroup ? L($"{drag.Entities.Length} objets")
            : state.World.Names?.Describe(drag.Main.ArchetypeHash) ?? $"0x{drag.Main.ArchetypeHash:X8}";
        string verb = drag.Tool switch
        {
            TransformTool.Rotate => L("Tourner"),
            TransformTool.Scale => L("Redimensionner"),
            _ => L("Déplacer"),
        };
        state.History.Add(drag.IsGroup
            ? state.FollowCollision(new GroupPlacementEdit(drag.Entities, drag.Starts, ends, $"{verb} {name}"))
            : state.FollowCollision(new PlacementEdit(drag.Main, drag.Starts[0], ends[0], $"{verb} {name}")));
    }

    // --- Drawing ---

    private static uint Color(Vector4 color, float alpha = 1f) => ImGui.GetColorU32(color with { W = color.W * alpha });

    private static Vector4 Highlight(Vector4 color) => Vector4.Lerp(color, Vector4.One, 0.45f) with { W = 1f };

    private const uint Shadow = 0x80000000; // Black at 50 % (ImGui colors are ABGR).

    private Vector4 HandleColor(Handle handle, Vector4 baseColor) =>
        handle == _hovered || handle == _drag?.Handle ? Highlight(baseColor) : baseColor;

    private bool Shown(Handle handle) => _drag is null || _drag.Handle == handle;

    private void Draw(TransformTool tool, Vector2 mouse)
    {
        if (!TryProject(_pivot, out var center))
            return;
        var drawList = ImGui.GetBackgroundDrawList();
        drawList.PushClipRect(_origin, _origin + _size, false);

        switch (tool)
        {
            case TransformTool.Move: DrawMove(drawList, center); break;
            case TransformTool.Rotate: DrawRotate(drawList); break;
            case TransformTool.Scale: DrawScale(drawList, center); break;
        }
        drawList.AddCircleFilled(center, 3f, Shadow);
        drawList.AddCircleFilled(center, 2f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.9f)));

        DrawStick(drawList);
        if (_drag is { Feedback.Length: > 0 } drag)
            DrawFeedback(drawList, mouse + new Vector2(18f, 16f), drag.Feedback + StepFeedback(drag));
        else if (_drag is null && tool == TransformTool.Rotate && _hovered.Kind == Kind.Ring)
            DrawFeedback(drawList, mouse + new Vector2(18f, 16f), AxisNames[_hovered.Axis]);
        drawList.PopClipRect();
    }

    // Shift held: the point of the moved objects that sticks and, once stuck, the point it went onto.
    private void DrawStick(ImDrawListPtr drawList)
    {
        if (_drag is not { SnapSource: >= 0, SnapSources: { } sources } drag || drag.SnapSource >= sources.Length || drag.Entities.Length == 0)
            return;
        var moved = drag.Main.Position - drag.Starts[^1].Position;
        if (!TryProject(sources[drag.SnapSource] + moved, out var source))
            return;
        uint accent = ImGui.GetColorU32(UiTheme.Accent);
        if (drag.SnapTarget is { } target && TryProject(target, out var stuck))
        {
            drawList.AddCircle(stuck, 9f, Shadow, 0, 4f);
            drawList.AddCircle(stuck, 9f, accent, 0, 2f);
        }
        drawList.AddCircleFilled(source, 5f, Shadow);
        drawList.AddCircleFilled(source, 4f, drag.Snapped ? accent : ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.9f)));
    }

    private void Line(ImDrawListPtr drawList, Vector2 a, Vector2 b, uint color, float thickness)
    {
        drawList.AddLine(a, b, Shadow, thickness + 2f);
        drawList.AddLine(a, b, color, thickness);
    }

    private void DrawMove(ImDrawListPtr drawList, Vector2 center)
    {
        // Planes first (under the arrows): small squares, colored like the axis perpendicular to them.
        for (int n = 0; n < 3; n++)
        {
            var handle = new Handle(Kind.Plane, n);
            if (!Shown(handle) || !PlaneUsable(n) || !TryProjectAll(PlaneCorners(n), out var c))
                continue;
            var color = HandleColor(handle, AxisColors[n]);
            bool lit = handle == _hovered || handle == _drag?.Handle;
            drawList.AddQuadFilled(c[0], c[1], c[2], c[3], Color(color, lit ? 0.55f : 0.28f));
            drawList.AddQuad(c[0], c[1], c[2], c[3], Color(color, 0.9f), 1f);
        }

        for (int a = 0; a < 3; a++)
        {
            var handle = new Handle(Kind.Axis, a);
            if (!Shown(handle) || !AxisUsable(a) || !TryProject(_pivot + _axes[a] * _length, out var tip))
                continue;
            if (_drag?.Handle == handle)
                DrawGuide(drawList, _drag.StartPivot, _axes[a], AxisColors[a]);
            uint color = Color(HandleColor(handle, AxisColors[a]));
            var direction = Vector2.Normalize(tip - center);
            var normal = new Vector2(-direction.Y, direction.X);
            Line(drawList, center, tip, color, 2.5f);
            var point = tip + direction * 13f;
            drawList.AddTriangleFilled(point + direction * 1.5f, tip + normal * 6.5f, tip - normal * 6.5f, Shadow);
            drawList.AddTriangleFilled(point, tip + normal * 5.5f, tip - normal * 5.5f, color);
            AxisLetter(drawList, point + direction * 9f, a, color);
        }
    }

    // The axis named by its letter, not only by its colour (colour-blind users).
    private static void AxisLetter(ImDrawListPtr drawList, Vector2 at, int axis, uint color)
    {
        string text = AxisNames[axis];
        var corner = at - ImGui.CalcTextSize(text) * 0.5f;
        drawList.AddText(corner + new Vector2(1f, 1f), Shadow, text);
        drawList.AddText(corner, color, text);
    }

    private void DrawGuide(ImDrawListPtr drawList, Vector3 start, Vector3 axis, Vector4 color)
    {
        float reach = _length * 25f;
        if (TryProject(start - axis * reach, out var a) && TryProject(start + axis * reach, out var b))
            drawList.AddLine(a, b, Color(color, 0.35f), 1f);
    }

    private void DrawRotate(ImDrawListPtr drawList)
    {
        // The ring facing the camera most is drawn last (on top).
        int[] rings = _boxMode ? [2] : [0, 1, 2];
        foreach (int a in rings.OrderBy(i => MathF.Abs(Vector3.Dot(_axes[i], _viewDirection))))
        {
            var handle = new Handle(Kind.Ring, a);
            if (!Shown(handle))
                continue;
            var color = HandleColor(handle, AxisColors[a]);
            for (int i = 0; i < RingSegments; i++)
            {
                var p0 = RingPoint(a, MathF.Tau * i / RingSegments);
                var p1 = RingPoint(a, MathF.Tau * (i + 1) / RingSegments);
                if (!TryProject(p0, out var s0) || !TryProject(p1, out var s1))
                    continue;
                if (FacesCamera((p0 + p1) * 0.5f))
                    Line(drawList, s0, s1, Color(color), 2.5f);
                else
                    drawList.AddLine(s0, s1, Color(color, 0.22f), 1.5f);
            }
        }

        // Swept angle while turning.
        if (_drag is { Handle.Kind: Kind.Ring } drag && TryProject(_pivot, out var center))
        {
            float degrees = drag.Angle * 180f / MathF.PI;
            if (ImGui.GetIO().KeyCtrl) degrees = GizmoMath.Snap(degrees, RotateStep);
            float sweep = Math.Clamp(degrees * MathF.PI / 180f, -MathF.Tau, MathF.Tau);
            int steps = Math.Max(2, (int)(MathF.Abs(sweep) / MathF.Tau * RingSegments));
            uint fill = Color(AxisColors[drag.Handle.Axis], 0.18f);
            Vector2? previous = null;
            for (int i = 0; i <= steps; i++)
            {
                if (!TryProject(RingPoint(drag.Handle.Axis, drag.StartAngle + sweep * i / steps), out var s))
                    continue;
                if (previous is { } p)
                    drawList.AddTriangleFilled(center, p, s, fill);
                previous = s;
            }
            if (TryProject(RingPoint(drag.Handle.Axis, drag.StartAngle), out var from))
                drawList.AddLine(center, from, Color(Vector4.One, 0.5f), 1f);
            if (previous is { } to)
                drawList.AddLine(center, to, Color(Vector4.One, 0.9f), 1.5f);
        }
    }

    private void DrawScale(ImDrawListPtr drawList, Vector2 center)
    {
        for (int a = 0; a < (_spotMode ? 2 : 3); a++)
        {
            var handle = new Handle(Kind.ScaleAxis, a);
            // X and Y change the same horizontal scale: both light up together.
            bool lit = _hovered.Kind == Kind.ScaleAxis && SameScale(_hovered.Axis, a)
                || _drag?.Handle.Kind == Kind.ScaleAxis && SameScale(_drag.Handle.Axis, a)
                || _hovered.Kind == Kind.ScaleUniform || _drag?.Handle.Kind == Kind.ScaleUniform;
            bool shown = _drag is null || lit;
            if (!shown || !AxisUsable(a) || !TryProject(_pivot + _axes[a] * _length, out var tip))
                continue;
            uint color = Color(lit ? Highlight(AxisColors[a]) : AxisColors[a]);
            Line(drawList, center, tip, color, 2.5f);
            drawList.AddRectFilled(tip - new Vector2(6f), tip + new Vector2(6f), Shadow, 2f);
            drawList.AddRectFilled(tip - new Vector2(5f), tip + new Vector2(5f), color, 2f);
            if (Vector2.Distance(tip, center) > 1f)
                AxisLetter(drawList, tip + Vector2.Normalize(tip - center) * 16f, a, color);
        }

        var uniform = new Handle(Kind.ScaleUniform);
        if (Shown(uniform))
        {
            uint color = Color(HandleColor(uniform, new Vector4(0.85f, 0.86f, 0.9f, 1f)));
            drawList.AddRectFilled(center - new Vector2(7f), center + new Vector2(7f), Shadow, 2f);
            drawList.AddRect(center - new Vector2(6f), center + new Vector2(6f), color, 2f, ImDrawFlags.None, 2f);
        }
    }

    private bool SameScale(int a, int b) => _boxMode ? a == b : (a < 2) == (b < 2);

    private static void DrawFeedback(ImDrawListPtr drawList, Vector2 position, string text)
    {
        var size = ImGui.CalcTextSize(text);
        var padding = new Vector2(7f, 4f);
        drawList.AddRectFilled(position, position + size + padding * 2f, ImGui.GetColorU32(new Vector4(0.09f, 0.10f, 0.12f, 0.92f)), 4f);
        drawList.AddText(position + padding, ImGui.GetColorU32(new Vector4(0.92f, 0.93f, 0.96f, 1f)), text);
    }
}
