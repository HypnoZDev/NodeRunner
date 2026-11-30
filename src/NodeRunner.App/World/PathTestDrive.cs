using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using NodeRunner.Data.Paths;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// A car (road nodes) or a walker (pedestrian nodes) that goes along the road network from a node, the way the game's
// traffic would: only by the links, in the direction their lanes allow, picking a way at random at a junction and never
// turning back. It stops where no link leads on, to show a dead end, a link the wrong way or a gap in the network.
internal sealed class PathTestDrive : IDisposable
{
    public const string VehicleName = "tailgater";
    public const string WalkerName = "a_m_y_hipster_01";
    private const string WalkDictionary = "move_m@generic";
    private const float WalkSpeed = 1.5f;
    // Metres per second for the node speeds slow, normal, fast, very fast.
    private static readonly float[] Speeds = [8f, 13f, 19f, 26f];
    // Lane widths of the game (normal, narrow road).
    private const float LaneWidth = 5.4f;
    private const float NarrowLaneWidth = 4f;
    private const float Acceleration = 4f;
    private const float Braking = 6f;
    private const int MaxTrail = 600;

    public enum Halt { None, DeadEnd, OnlyBack, Unloaded, NodeGone, SwitchedOff }

    private PathNetwork? _network;
    private int _revision;
    private Leg? _previousLeg, _leg;
    // The legs already picked after the current one, enough to brake in time; _pending says why none follows the last.
    private readonly List<Leg> _ahead = [];
    private Halt _pending;
    private const float LookAhead = 80f;
    // Sideways grip for the speed in a turn (m/s²).
    private const float Grip = 5f;
    private int _lane;
    private float _along, _speed;
    private bool _placed;
    private readonly Random _random = new();
    private readonly List<Vector3> _trail = [];
    private PreviewModel? _model;
    private string? _opened;
    private Task<AnimationClip?>? _walkLoading;
    private AnimationClip? _walk;
    private Matrix4x4[]? _pose;
    private Quaternion _rotation = Quaternion.Identity;
    private Vector3[]? _paint;

    public bool IsActive => _network is not null;

    public bool IsWalker { get; private set; }

    // The node it left from, to start again.
    public PathNode? StartNode { get; private set; }

    // Nodes passed since the start.
    public int Passed { get; private set; }

    // Why it stopped (None while it moves), and the node where it did.
    public Halt Stopped { get; private set; }
    public PathNode? StoppedAt { get; private set; }

    public Matrix4x4 World { get; private set; }

    public Vector3 Position { get; private set; }

    // The camera stays behind it until the test stops or the camera is moved by hand.
    public bool Following { get; set; }
    private Vector3? _followedFrom;
    private Vector2 _followedLook;

    public void Start(PathNetwork network, PathNode node)
    {
        _network = network;
        _revision = network.Revision;
        StartNode = node;
        _previousLeg = _leg = null;
        _ahead.Clear();
        _along = 0f;
        _speed = 0f;
        _placed = false;
        _trail.Clear();
        Passed = 0;
        Stopped = Halt.None;
        StoppedAt = null;
        IsWalker = node.IsPedestrian;
        Position = node.Position;
        // A lane at random, kept as long as the road has it.
        _lane = _random.Next(8);
        var (leg, why) = Choose(node, null);
        if (leg is null)
        {
            Stopped = why;
            StoppedAt = node;
            World = Matrix4x4.CreateTranslation(node.Position);
            return;
        }
        _leg = leg;
        FillAhead();
        Place(0f);
    }

    public void Stop()
    {
        _network = null;
        Following = false;
        StartNode = null;
        _previousLeg = _leg = null;
        _ahead.Clear();
        _trail.Clear();
        Stopped = Halt.None;
        StoppedAt = null;
    }

    // Once a frame: reads the model (and the walk), moves on by the time since the last frame.
    public void Update(WorldLoader world, ModelRenderer renderer, float seconds)
    {
        if (_network is not { } network)
            return;
        if (world.PathNetwork != network)
        {
            Stop();
            return;
        }
        OpenModel(world);
        _model?.Update(renderer);
        if (IsWalker && _walk is null && _walkLoading is { IsCompleted: true } loading)
        {
            _walk = loading.IsCompletedSuccessfully ? loading.Result : null;
            _walkLoading = null;
        }
        Advance(seconds);
    }

    // Starts again from the same node, the camera still following if it was.
    public void Restart()
    {
        if (_network is { } network && StartNode is { } node && network.GetNode(node.Id) == node)
        {
            bool following = Following;
            Start(network, node);
            Following = following;
        }
    }

    // Once a frame before the view is drawn: the camera eases to its place behind the car or the walker.
    public void Follow(Camera camera, float seconds)
    {
        if (!IsActive || !Following)
        {
            _followedFrom = null;
            return;
        }
        if (_followedFrom is { } placed && (Vector3.DistanceSquared(placed, camera.Position) > 1e-4f
            || Vector2.DistanceSquared(_followedLook, new Vector2(camera.Yaw, camera.Pitch)) > 1e-6f))
        {
            Following = false; // Moved with the keys or the mouse.
            _followedFrom = null;
            return;
        }
        var forward = Vector3.Transform(Vector3.UnitY, _rotation);
        forward = Vector3.Normalize(new Vector3(forward.X, forward.Y, 0f) + new Vector3(0f, 0f, 1e-4f));
        var (distance, height, look) = IsWalker ? (4.5f, 1.8f, 1.2f) : (10f, 3.8f, 1.2f);
        var wanted = Position - forward * distance + new Vector3(0f, 0f, height);
        camera.Position = _followedFrom is null ? wanted : Vector3.Lerp(camera.Position, wanted, 1f - MathF.Exp(-Math.Clamp(seconds, 0f, 0.1f) * 5f));
        camera.LookAt(Position + new Vector3(0f, 0f, look));
        _followedFrom = camera.Position;
        _followedLook = new Vector2(camera.Yaw, camera.Pitch);
    }

    // Moves on by that time along the legs, speeding up, slowing down in the turns and before a stop.
    public void Advance(float seconds)
    {
        if (_network is { } network && network.Revision != _revision)
        {
            // Links changed meanwhile: the next way is picked again.
            _revision = network.Revision;
            _ahead.Clear();
            if (Stopped == Halt.None)
                FillAhead();
        }
        float dt = Math.Clamp(seconds, 0f, 0.1f);
        if (Stopped == Halt.None && _leg is { } first)
        {
            _speed = IsWalker ? WalkSpeed : MoveToward(_speed, WantedSpeed(first), dt);
            // In a corner the curve is longer or shorter than the node line: the same speed along the curve.
            float step = _speed * dt * CornerStretch();
            while (step > 0f && Stopped == Halt.None && _leg is { } leg)
            {
                if (_along + step < leg.Length)
                {
                    _along += step;
                    break;
                }
                step -= leg.Length - _along;
                Passed++;
                if (_next is not { } next)
                {
                    _along = leg.Length;
                    Stopped = _pending;
                    StoppedAt = leg.To;
                    break;
                }
                _along = 0f;
                _previousLeg = leg;
                _leg = next;
                _ahead.RemoveAt(0);
                FillAhead();
            }
        }
        Place(dt);
    }

    private Leg? _next => _ahead.Count > 0 ? _ahead[0] : null;

    // Picks the way on until LookAhead metres past the current leg, or until no link leads on.
    private void FillAhead()
    {
        if (_leg is not { } leg)
            return;
        float length = _ahead.Sum(l => l.Length);
        var last = _ahead.Count > 0 ? _ahead[^1] : leg;
        _pending = Halt.None;
        while (length < LookAhead)
        {
            var (next, why) = Choose(last.To, last);
            if (next is null)
            {
                _pending = why;
                return;
            }
            _ahead.Add(next);
            length += next.Length;
            last = next;
        }
    }

    // A leg: from a node to the next, with the side offset of the lane taken (metres to the right of the way).
    private sealed record Leg(PathNode From, PathNode To, float Offset)
    {
        public float Length { get; } = MathF.Max(Vector3.Distance(From.Position, To.Position), 0.01f);
        public Vector3 Direction => Vector3.Normalize(To.Position - From.Position + new Vector3(0f, 0f, 1e-6f));
        public Vector3 Right
        {
            get
            {
                var d = To.Position - From.Position;
                var side = new Vector3(d.Y, -d.X, 0f);
                return side.LengthSquared() > 1e-8f ? Vector3.Normalize(side) : Vector3.UnitX;
            }
        }
    }

    // The way on from node (reached by the leg "from", null at the start), the way the game's traffic picks it: by a
    // link whose lanes go that way (any link on foot), not a lane change (shortcut), not back nor in a hairpin, and not
    // into nodes switched off by default (alleys, car parks) unless it already drives on them; at random among the rest.
    private (Leg? Leg, Halt Why) Choose(PathNode node, Leg? from)
    {
        if (_network is not { } network)
            return (null, Halt.NodeGone);
        if (network.GetArea(node.Id.AreaId) is not { } area || network.GetNode(node.Id) != node)
            return (null, Halt.NodeGone);
        var ways = new List<(PathLink Link, PathNode Target)>();
        bool back = false, unloaded = false, switchedOff = false;
        foreach (var link in area.LinksOf(node))
        {
            if (!IsWalker && (link.LanesForward == 0 || link.IsShortcut))
                continue;
            if (network.GetNode(link.Target) is not { } target)
            {
                unloaded = true;
                continue;
            }
            if (target == from?.From || (!IsWalker && from is not null && IsHairpin(from, node, target)))
            {
                back = true;
                continue;
            }
            if (!IsWalker && target.IsSwitchedOff && !node.IsSwitchedOff)
            {
                switchedOff = true;
                continue;
            }
            ways.Add((link, target));
        }
        if (ways.Count == 0)
            return (null, unloaded ? Halt.Unloaded : switchedOff ? Halt.SwitchedOff : back ? Halt.OnlyBack : Halt.DeadEnd);
        var (chosen, to) = ways[_random.Next(ways.Count)];
        if (!IsWalker && chosen.LanesForward > 0)
            _lane = Math.Min(_lane, chosen.LanesForward - 1);
        return (new Leg(node, to, IsWalker ? 0f : LaneCentre(chosen, _lane)), Halt.None);
    }

    // Sharper than 120°: the link of the other way of a divided road, or a U-turn through the central reservation.
    private static bool IsHairpin(Leg from, PathNode node, PathNode target)
    {
        var a = from.Direction with { Z = 0f };
        var b = (target.Position - node.Position) with { Z = 0f };
        if (a.LengthSquared() < 1e-6f || b.LengthSquared() < 1e-6f)
            return false;
        return Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)) < -0.5f;
    }

    // Distance from the node line to the middle of the lane, to the right: lanes of a one-way link spread around the
    // line, those of a two-way link start past half the central reservation; a single track keeps to the middle.
    public static float LaneCentre(PathLink link, int lane)
    {
        float width = link.IsNarrowRoad ? NarrowLaneWidth : LaneWidth;
        lane = Math.Clamp(lane, 0, Math.Max(link.LanesForward - 1, 0));
        if (link.LanesBackward == 0)
            return (lane - (link.LanesForward - 1) * 0.5f) * width;
        if (link.IsSingleTrack)
            return 0f;
        return link.CentreWidth * 0.5f + (lane + 0.5f) * width;
    }

    // The speed of the node, low enough for the turns ahead (braking in time) and down to a crawl at the stop.
    private float WantedSpeed(Leg leg)
    {
        float speed = Speeds[Math.Clamp(leg.From.Values.Speed, 0, 3)];
        if (_previousLeg is { } previous && _along < CornerRadius(previous, leg))
            speed = MathF.Min(speed, CornerSpeed(previous, leg));
        float distance = leg.Length - _along;
        var from = leg;
        foreach (var next in _ahead)
        {
            float r = CornerRadius(from, next);
            float corner = MathF.Min(CornerSpeed(from, next), Speeds[Math.Clamp(next.From.Values.Speed, 0, 3)]);
            speed = MathF.Min(speed, MathF.Sqrt(corner * corner + 2f * Braking * MathF.Max(0f, distance - r)));
            distance += next.Length;
            from = next;
        }
        if (_pending != Halt.None)
            speed = MathF.Min(speed, MathF.Max(1.5f, MathF.Sqrt(2f * Braking * distance)));
        return speed;
    }

    // Fastest through the corner from a to b: the turn over its curve gives its radius, the grip the speed.
    private float CornerSpeed(Leg a, Leg b)
    {
        var u = new Vector2(a.Direction.X, a.Direction.Y);
        var v = new Vector2(b.Direction.X, b.Direction.Y);
        if (u.LengthSquared() < 1e-6f || v.LengthSquared() < 1e-6f)
            return float.MaxValue;
        float half = MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(u), Vector2.Normalize(v)), -1f, 1f)) * 0.5f;
        if (half < 0.01f)
            return float.MaxValue;
        float radius = CornerRadius(a, b) / MathF.Tan(half);
        return MathF.Max(3f, MathF.Sqrt(Grip * radius));
    }

    private static float MoveToward(float speed, float wanted, float dt) =>
        speed < wanted ? MathF.Min(wanted, speed + Acceleration * dt) : MathF.Max(wanted, speed - Braking * dt);

    private float CornerRadius(Leg a, Leg b) => MathF.Min(IsWalker ? 1.5f : 9f, MathF.Min(a.Length, b.Length) * 0.5f);

    private void AddTrail(Vector3 point)
    {
        if (_trail.Count > 0 && Vector3.DistanceSquared(_trail[^1], point) < 4f)
            return;
        _trail.Add(point);
        if (_trail.Count > MaxTrail)
            _trail.RemoveAt(0);
    }

    // On its lane along the leg, rounding the corners from one lane line to the next (a curve that starts and ends
    // along both), turned along the way.
    private void Place(float dt)
    {
        if (_leg is not { } leg)
            return;
        var (position, tangent) = PointOn(leg, _along);
        if (_next is { } next && leg.Length - _along < CornerRadius(leg, next))
        {
            float r = CornerRadius(leg, next);
            (position, tangent) = Corner(leg, next, r, (_along - (leg.Length - r)) / (2f * r));
        }
        else if (_previousLeg is { } previous && _along < CornerRadius(previous, leg))
        {
            float r = CornerRadius(previous, leg);
            (position, tangent) = Corner(previous, leg, r, 0.5f + _along / (2f * r));
        }
        Position = position;
        AddTrail(position);
        var turn = Facing(Vector3.Zero, tangent);
        _rotation = _placed ? Quaternion.Slerp(_rotation, turn, Math.Clamp(dt * 12f, 0f, 1f)) : turn;
        _placed = true;
        // Wheels or feet on the node's height.
        float lift = _model?.Model is not null ? -_model.BoundsMin.Z : IsWalker ? 1f : 0.7f;
        World = Matrix4x4.CreateFromQuaternion(_rotation) * Matrix4x4.CreateTranslation(position + new Vector3(0f, 0f, lift));
    }

    private static (Vector3 Point, Vector3 Tangent) PointOn(Leg leg, float along) =>
        (leg.From.Position + leg.Direction * along + leg.Right * leg.Offset, leg.Direction);

    // The curve from r before the node on leg a to r after it on leg b, at t (0 to 1): leaves and joins both lane
    // lines along them, also when only the lane moves aside.
    private static (Vector3 Point, Vector3 Tangent) Corner(Leg a, Leg b, float r, float t)
    {
        var start = PointOn(a, a.Length - r).Point;
        var end = PointOn(b, r).Point;
        float handle = Vector3.Distance(start, end) / 3f;
        var c1 = start + a.Direction * handle;
        var c2 = end - b.Direction * handle;
        t = Math.Clamp(t, 0f, 1f);
        float s = 1f - t;
        var point = s * s * s * start + 3f * s * s * t * c1 + 3f * s * t * t * c2 + t * t * t * end;
        var tangent = 3f * s * s * (c1 - start) + 6f * s * t * (c2 - c1) + 3f * t * t * (end - c2);
        return (point, tangent.LengthSquared() > 1e-8f ? tangent : b.Direction);
    }

    // Node line covered for one metre along the curve of the corner it is in (1 out of the corners).
    private float CornerStretch()
    {
        if (_leg is not { } leg)
            return 1f;
        Leg a, b;
        if (_next is { } next && leg.Length - _along < CornerRadius(leg, next))
            (a, b) = (leg, next);
        else if (_previousLeg is { } previous && _along < CornerRadius(previous, leg))
            (a, b) = (previous, leg);
        else
            return 1f;
        float r = CornerRadius(a, b), length = 0f;
        var last = Corner(a, b, r, 0f).Point;
        for (int i = 1; i <= 8; i++)
        {
            var point = Corner(a, b, r, i / 8f).Point;
            length += Vector3.Distance(last, point);
            last = point;
        }
        return length > 0.01f ? Math.Clamp(2f * r / length, 0.2f, 2f) : 1f;
    }

    // Turned so that its front (+Y) looks from a to b, level.
    private static Quaternion Facing(Vector3 a, Vector3 b)
    {
        var d = (b - a) with { Z = 0f };
        if (d.LengthSquared() < 1e-6f)
            return Quaternion.Identity;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(-d.X, d.Y));
    }

    private void OpenModel(WorldLoader world)
    {
        string name = IsWalker ? WalkerName : VehicleName;
        if (_opened == name || world.Models is not { } models)
            return;
        _opened = name;
        _model?.Dispose();
        _model = new PreviewModel();
        _paint = null;
        uint hash = Joaat.Hash(name);
        if (IsWalker)
        {
            _model.Open(ViewerCatalog.Ped(models, name, null), world);
            if (world.Content is { } content)
                _walkLoading = Task.Run(() =>
                {
                    try
                    {
                        return Gta5PlayGame.Find(Gta5PlayGame.ReadDictionary(content, WalkDictionary), "walk");
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException)
                    {
                        return null; // Shown standing.
                    }
                });
        }
        else if (models.FragmentPath(hash) is { } path)
        {
            _model.Open(new ViewerItem(name, ViewerKind.Vehicle, new ModelLocation(path, hash, hash)), world);
            if (world.Vehicles is { } vehicles)
            {
                var sets = vehicles.Paints.VariationOf(hash)?.ColorSets;
                _paint = VehiclePaintColors.From(vehicles.Paints, sets is { Count: > 0 } ? sets[0].Indices : VehiclePaintColors.Default);
            }
        }
    }

    // The car or walker, with the scene's models.
    public void DrawModel(ModelRenderer renderer, Matrix4x4 viewProjection)
    {
        if (!IsActive || _model?.Model is not { } model)
            return;
        bool posed = IsWalker && ScenarioClips.Pose(_model.Data, _walk, 0f, ref _pose);
        foreach (var pass in (ReadOnlySpan<ModelPass>)[ModelPass.Solid, ModelPass.Translucent])
        {
            renderer.Begin(pass);
            renderer.VehiclePaint = _paint;
            renderer.BonePose = posed ? _pose : null;
            renderer.Draw(model, World, viewProjection, Vector3.One);
        }
        renderer.VehiclePaint = null;
        renderer.BonePose = null;
    }

    // The way gone so far, a box while the model is read, and a red mark where it stopped.
    public void DrawLines(ColorRenderer lines, Matrix4x4 viewProjection, Vector3 cameraPosition)
    {
        if (!IsActive)
            return;
        var trail = new Vector4(0.3f, 0.85f, 1f, 1f);
        var lift = new Vector3(0f, 0f, 0.5f);
        for (int i = 1; i < _trail.Count; i++)
            lines.AddLine(_trail[i - 1] + lift, _trail[i] + lift, trail);
        if (_trail.Count > 0)
            lines.AddLine(_trail[^1] + lift, Position + lift, trail);
        if (_model?.Model is null)
        {
            var size = IsWalker ? new Vector3(0.3f, 0.3f, 0.9f) : new Vector3(0.9f, 2.3f, 0.7f);
            lines.AddBox(-size, size, World, trail);
        }
        if (StoppedAt is { } stop)
        {
            var red = new Vector4(1f, 0.25f, 0.2f, 1f);
            var p = stop.Position + lift;
            lines.AddBox(p - new Vector3(1.2f), p + new Vector3(1.2f), Matrix4x4.Identity, red);
            lines.AddLine(p, p + new Vector3(0f, 0f, 6f), red);
        }
        lines.Flush(viewProjection, cameraPosition, onTop: true);
    }

    public void Dispose()
    {
        _model?.Dispose();
        _model = null;
        _opened = null;
    }
}
