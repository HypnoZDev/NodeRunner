using System.Numerics;
using NodeRunner.Data.Trains;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// A point of a train track.
internal sealed record TrainNodeSelection(TrainTrack Track, int Index)
{
    public TrainTrackNode? Node => Index >= 0 && Index < Track.Nodes.Count ? Track.Nodes[Index] : null;
}

// The game's train tracks, whole, seen through the ground (tunnels, metro): a line along each track in the colour of its
// points' type, a tick at each point, a bigger mark at the station stops and arrows every so often showing which way
// the trains run.
internal sealed class TrainTrackLayer : IDisposable
{
    public const string LayerName = "TrainTracks";

    private const float FadeDistance = 6000f;
    private const float HiddenLineOpacity = 0.55f;
    private const float Raise = 0.15f;          // Lines just above the points, not hidden by the rails.
    private const float TickSize = 0.5f;
    private const float StationHeight = 4f;
    private const float ArrowSpacing = 60f;
    private const float ArrowSize = 1.6f;
    private const float PickPixels = 10f;
    private const float MaxPickDistance = 2000f;
    // Lines drawn again shifted by a pixel around: 2 pixels wide, whatever the distance.
    private static readonly Vector2[] LineOffsets = [new(0, 0), new(1, 0), new(0, 1), new(1, 1)];

    public static readonly Vector4 RailColor = new(1f, 0.55f, 0.15f, 1f);
    public static readonly Vector4 TunnelColor = new(0.65f, 0.45f, 1f, 1f);
    public static readonly Vector4 StationColor = new(0.3f, 0.95f, 0.45f, 1f);
    private static readonly Vector4 SelectedColor = new(1f, 0.95f, 0.35f, 1f);
    private static readonly Vector4 SelectedTrackColor = new(1f, 0.95f, 0.35f, 0.55f);

    private ColorMesh? _lines;
    private TrainTrackSet? _set;

    public int TrackCount => _set?.Tracks.Count ?? 0;

    public int NodeCount => _set?.NodeCount ?? 0;

    public static Vector4 ColorOf(TrainTrackNode node) => node.IsStation ? StationColor : node.IsTunnel ? TunnelColor : RailColor;

    // set: the tracks with the project's changes (a new set after each change).
    public void Update(TrainTrackSet? set, ColorRenderer renderer, bool enabled)
    {
        if (!enabled || set == _set)
            return;
        _set = set;
        _lines?.Dispose();
        _lines = null;
        if (set is null)
            return;
        var batch = new LineBatch();
        foreach (var track in set.Tracks)
            AddTrack(batch.AddLine, track, null);
        _lines = renderer.CreateMesh(batch);
    }

    public void Draw(ColorRenderer renderer, Matrix4x4 viewProjection, Vector3 cameraPosition, Vector2 viewport)
    {
        if (_lines is not { } lines)
            return;
        foreach (var offset in LineOffsets)
            renderer.DrawXRay(lines, Shifted(viewProjection, offset, viewport), cameraPosition, FadeDistance, HiddenLineOpacity);
    }

    // The selected points' whole track in yellow, the points marked large (the last chosen with its direction), over everything.
    public static void DrawSelected(ColorRenderer lines, TrainNodeSelection selection, IReadOnlyList<int> others, Matrix4x4 viewProjection,
        Vector3 cameraPosition)
    {
        if (selection.Node is null)
            return;
        AddTrack(lines.AddLine, selection.Track, SelectedTrackColor);
        foreach (int index in others)
        {
            if (index >= selection.Track.Nodes.Count)
                continue;
            var p = selection.Track.Nodes[index].Position + new Vector3(0, 0, Raise);
            bool main = index == selection.Index;
            float s = TickSize * (main ? 3f : 2f);
            lines.AddLine(p - new Vector3(s, 0, 0), p + new Vector3(s, 0, 0), SelectedColor);
            lines.AddLine(p - new Vector3(0, s, 0), p + new Vector3(0, s, 0), SelectedColor);
            lines.AddLine(p, p + new Vector3(0, 0, StationHeight * (main ? 1.5f : 0.75f)), SelectedColor);
            if (main)
                AddArrow(lines.AddLine, p, selection.Track.DirectionAt(selection.Index), ArrowSize * 2f, SelectedColor);
        }
        lines.Flush(viewProjection, cameraPosition, onTop: true);
    }

    // The points seen in a rectangle of the screen, of the track that has the most of them.
    public (TrainTrack Track, List<int> Indices)? PickNodes(Matrix4x4 viewProjection, Vector2 min, Vector2 max, Vector2 viewport)
    {
        if (_set is not { } set)
            return null;
        (TrainTrack Track, List<int> Indices)? best = null;
        foreach (var track in set.Tracks)
        {
            var inside = new List<int>();
            // A loop's closing point is its first one.
            int count = Data.Trains.TrainTrackEditing.IsLoop(track.Nodes) ? track.Nodes.Count - 1 : track.Nodes.Count;
            for (int i = 0; i < count; i++)
            {
                var clip = Vector4.Transform(new Vector4(track.Nodes[i].Position, 1f), viewProjection);
                if (clip.W <= 0.1f || clip.W > MaxPickDistance)
                    continue;
                var screen = new Vector2((clip.X / clip.W * 0.5f + 0.5f) * viewport.X, (0.5f - clip.Y / clip.W * 0.5f) * viewport.Y);
                if (screen.X >= min.X && screen.Y >= min.Y && screen.X <= max.X && screen.Y <= max.Y)
                    inside.Add(i);
            }
            if (inside.Count > 0 && inside.Count > (best?.Indices.Count ?? 0))
                best = (track, inside);
        }
        return best;
    }

    // The point under the mouse: within a few pixels, the nearest on the screen (then to the camera).
    public TrainNodeSelection? Pick(Matrix4x4 viewProjection, Vector2 point, Vector2 viewport)
    {
        if (_set is not { } set)
            return null;
        TrainNodeSelection? best = null;
        float bestScore = float.MaxValue;
        foreach (var track in set.Tracks)
        {
            for (int i = 0; i < track.Nodes.Count; i++)
            {
                var clip = Vector4.Transform(new Vector4(track.Nodes[i].Position, 1f), viewProjection);
                if (clip.W <= 0.1f || clip.W > MaxPickDistance)
                    continue;
                var screen = new Vector2((clip.X / clip.W * 0.5f + 0.5f) * viewport.X, (0.5f - clip.Y / clip.W * 0.5f) * viewport.Y);
                float d = Vector2.DistanceSquared(screen, point);
                if (d > PickPixels * PickPixels)
                    continue;
                // A few pixels count less than the distance: the nearer of two points drawn on top of each other wins.
                float score = d + clip.W * 0.001f;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = new TrainNodeSelection(track, i);
                }
            }
        }
        return best;
    }

    private static void AddTrack(Action<Vector3, Vector3, Vector4> addLine, TrainTrack track, Vector4? only)
    {
        var up = new Vector3(0, 0, Raise);
        var nodes = track.Nodes;
        float sinceArrow = ArrowSpacing / 2;
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var p = node.Position + up;
            var color = only ?? ColorOf(node);
            if (i + 1 < nodes.Count)
            {
                var next = nodes[i + 1].Position + up;
                // Rail or tunnel colour: the station colour is for the stop's mark.
                var segment = only ?? (node.IsTunnel ? TunnelColor : RailColor);
                addLine(p, next, segment);
                float length = Vector3.Distance(p, next);
                sinceArrow += length;
                if (sinceArrow >= ArrowSpacing && length > ArrowSize)
                {
                    sinceArrow = 0;
                    AddArrow(addLine, (p + next) / 2, (next - p) / length, ArrowSize, segment);
                }
            }
            if (only is not null)
                continue;
            if (node.IsStation)
            {
                addLine(p, p + new Vector3(0, 0, StationHeight), color);
                addLine(p + new Vector3(-TickSize * 2, 0, StationHeight), p + new Vector3(TickSize * 2, 0, StationHeight), color);
                addLine(p + new Vector3(0, -TickSize * 2, StationHeight), p + new Vector3(0, TickSize * 2, StationHeight), color);
            }
            else
            {
                addLine(p, p + new Vector3(0, 0, TickSize), color);
            }
        }
    }

    // A flat chevron pointing along the direction.
    private static void AddArrow(Action<Vector3, Vector3, Vector4> addLine, Vector3 at, Vector3 direction, float size, Vector4 color)
    {
        var flat = new Vector3(direction.X, direction.Y, 0);
        if (flat.LengthSquared() < 1e-6f)
            return;
        flat = Vector3.Normalize(flat);
        var side = new Vector3(flat.Y, -flat.X, 0);
        var tip = at + flat * (size / 2);
        addLine(tip, tip - flat * size + side * (size * 0.6f), color);
        addLine(tip, tip - flat * size - side * (size * 0.6f), color);
    }

    // The projection moved by a few pixels on the screen.
    private static Matrix4x4 Shifted(Matrix4x4 viewProjection, Vector2 pixels, Vector2 viewport)
    {
        if (pixels == Vector2.Zero || viewport.X < 1 || viewport.Y < 1)
            return viewProjection;
        var shift = Matrix4x4.Identity;
        shift.M41 = pixels.X * 2f / viewport.X;
        shift.M42 = -pixels.Y * 2f / viewport.Y;
        return viewProjection * shift;
    }

    public void Dispose()
    {
        _lines?.Dispose();
        _lines = null;
    }
}
