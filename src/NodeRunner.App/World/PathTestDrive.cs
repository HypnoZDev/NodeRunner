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
    private const float LaneOffset = 2.5f;
    private const int MaxTrail = 400;

    public enum Halt { None, DeadEnd, OnlyBack, Unloaded, NodeGone }

    private PathNetwork? _network;
    private PathNode? _from, _to, _previous;
    private float _along;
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
        StartNode = node;
        _previous = null;
        _from = node;
        _to = null;
        _along = 0f;
        _trail.Clear();
        _trail.Add(node.Position);
        Passed = 0;
        Stopped = Halt.None;
        StoppedAt = null;
        IsWalker = node.IsPedestrian;
        Position = node.Position;
        _to = Next(node, null);
        if (_to is not null)
            _rotation = Facing(node.Position, _to.Position);
    }

    public void Stop()
    {
        _network = null;
        Following = false;
        StartNode = null;
        _from = _to = _previous = null;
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

    // Moves on by that time along the links.
    public void Advance(float seconds)
    {
        if (Stopped == Halt.None && _from is { } from && _to is { } to)
        {
            float speed = IsWalker ? WalkSpeed : Speeds[Math.Clamp(from.Values.Speed, 0, 3)];
            float step = speed * Math.Clamp(seconds, 0f, 0.1f);
            while (step > 0f && Stopped == Halt.None && _from is { } a && _to is { } b)
            {
                float length = Vector3.Distance(a.Position, b.Position);
                if (_along + step < length)
                {
                    _along += step;
                    break;
                }
                step -= length - _along;
                _along = 0f;
                Passed++;
                AddTrail(b.Position);
                _previous = a;
                _from = b;
                _to = Next(b, a);
            }
        }
        Place(seconds);
    }

    // The node to go to from node (coming from previous): a link whose lanes go that way (any link on foot), not back
    // where it came from, at random; null when there is none (Stopped says why).
    private PathNode? Next(PathNode node, PathNode? previous)
    {
        if (_network is not { } network)
            return null;
        if (network.GetArea(node.Id.AreaId) is not { } area || network.GetNode(node.Id) != node)
            return StopAt(Halt.NodeGone, node);
        var ways = new List<PathNode>();
        bool back = false, unloaded = false;
        foreach (var link in area.LinksOf(node))
        {
            if (!IsWalker && link.LanesForward == 0)
                continue;
            if (network.GetNode(link.Target) is not { } target)
            {
                unloaded = true;
                continue;
            }
            if (target == previous)
            {
                back = true;
                continue;
            }
            ways.Add(target);
        }
        if (ways.Count > 0)
            return ways[_random.Next(ways.Count)];
        return StopAt(unloaded ? Halt.Unloaded : back ? Halt.OnlyBack : Halt.DeadEnd, node);
    }

    private PathNode? StopAt(Halt why, PathNode node)
    {
        Stopped = why;
        StoppedAt = node;
        return null;
    }

    private void AddTrail(Vector3 point)
    {
        _trail.Add(point);
        if (_trail.Count > MaxTrail)
            _trail.RemoveAt(0);
    }

    private void Place(float seconds)
    {
        if (_from is not { } from)
            return;
        var position = from.Position;
        if (_to is { } to)
        {
            float length = Vector3.Distance(from.Position, to.Position);
            position = Vector3.Lerp(from.Position, to.Position, length > 0.01f ? _along / length : 0f);
            var turn = Facing(from.Position, to.Position);
            _rotation = Quaternion.Slerp(_rotation, turn, Math.Clamp(seconds * 6f, 0f, 1f));
            // On the right-hand side of a road that has lanes both ways.
            if (!IsWalker && _network?.GetArea(from.Id.AreaId)?.LinksOf(from).FirstOrDefault(l => l.Target == to.Id) is { LanesBackward: > 0 })
                position += Vector3.Transform(Vector3.UnitX, turn) * LaneOffset;
        }
        Position = position;
        // Wheels or feet on the node's height.
        float lift = _model?.Model is not null ? -_model.BoundsMin.Z : IsWalker ? 1f : 0.7f;
        World = Matrix4x4.CreateFromQuaternion(_rotation) * Matrix4x4.CreateTranslation(position + new Vector3(0f, 0f, lift));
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
