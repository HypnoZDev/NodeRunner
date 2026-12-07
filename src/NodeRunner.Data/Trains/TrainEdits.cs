using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.Trains;

// The train track changes of a project: whole tracks with new settings and points, by number in traintracks.xml.
// Saved next to the project (voies-ferrees.json); the track files are written again from them.
public sealed class TrainEdits
{
    public const string FileName = "voies-ferrees.json";

    private const int Format = 1;

    private readonly Dictionary<int, TrainTrackState> _changed = [];

    // Incremented on every change (the tracks shown and the savers compare it).
    public int Revision { get; private set; }

    public bool IsEmpty => _changed.Count == 0;

    public IReadOnlyDictionary<int, TrainTrackState> Changed => _changed;

    public bool TryGet(int track, out TrainTrackState state) => _changed.TryGetValue(track, out state!);

    // state: the track's new settings and points; null: back to the game's.
    public void Set(int track, TrainTrackState? state)
    {
        if (state is not null)
            _changed[track] = state;
        else if (!_changed.Remove(track))
            return;
        Revision++;
    }

    // ---- voies-ferrees.json ----

    private sealed record SavedTrack(int Number, string File, bool PingPong, bool StopsAtStations, bool MultiplayerStopsAtStations, float Speed,
        float BrakingDistance, float[] Points, int[] Kinds);

    private sealed record SavedEdits(int Format, List<SavedTrack>? Tracks);

    // files: the track's file name for a number ("trains1.dat"), kept to check it is the same track when read back.
    public string ToJson(Func<int, string> files) => JsonSerializer.Serialize(new SavedEdits(Format,
        _changed.OrderBy(c => c.Key).Select(c =>
        {
            var s = c.Value;
            var points = new float[s.Nodes.Length * 3];
            for (int i = 0; i < s.Nodes.Length; i++)
                (points[i * 3], points[i * 3 + 1], points[i * 3 + 2]) = (s.Nodes[i].Position.X, s.Nodes[i].Position.Y, s.Nodes[i].Position.Z);
            return new SavedTrack(c.Key, files(c.Key), s.IsPingPong, s.StopsAtStations, s.MultiplayerStopsAtStations, s.Speed, s.BrakingDistance,
                points, [.. s.Nodes.Select(n => n.Kind)]);
        }).ToList()), new JsonSerializerOptions { WriteIndented = true });

    public static TrainEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new TrainEdits();
        foreach (var t in saved.Tracks ?? [])
        {
            if (t.Number < 1 || t.Points is null || t.Kinds is null || t.Points.Length != t.Kinds.Length * 3 || t.Kinds.Length < 2)
                throw new InvalidDataException($"{FileName} : voie {t.Number} illisible.");
            var nodes = new TrainTrackNode[t.Kinds.Length];
            for (int i = 0; i < nodes.Length; i++)
                nodes[i] = new TrainTrackNode(new Vector3(t.Points[i * 3], t.Points[i * 3 + 1], t.Points[i * 3 + 2]), t.Kinds[i]);
            edits._changed[t.Number] = new TrainTrackState(t.PingPong, t.StopsAtStations, t.MultiplayerStopsAtStations, t.Speed, t.BrakingDistance, nodes);
        }
        return edits;
    }
}

// Changes to the points of a track. A looped track repeats its first point at the end: the two move, change and go
// together, so the loop stays closed.
public static class TrainTrackEditing
{
    public const int MinPoints = 2;

    public static bool IsLoop(IReadOnlyList<TrainTrackNode> nodes) =>
        nodes.Count > 2 && Vector3.DistanceSquared(nodes[0].Position, nodes[^1].Position) < 0.01f;

    // The index a point is selected by: the closing point of a loop is its first one.
    public static int Canonical(IReadOnlyList<TrainTrackNode> nodes, int index) => IsLoop(nodes) && index == nodes.Count - 1 ? 0 : index;

    private static HashSet<int> Expand(TrainTrackNode[] nodes, IEnumerable<int> indices)
    {
        var set = indices.Where(i => i >= 0 && i < nodes.Length).ToHashSet();
        if (IsLoop(nodes))
        {
            if (set.Contains(0))
                set.Add(nodes.Length - 1);
            if (set.Contains(nodes.Length - 1))
                set.Add(0);
        }
        return set;
    }

    public static TrainTrackNode[] Move(TrainTrackNode[] nodes, IEnumerable<int> indices, Vector3 delta)
    {
        var moved = (TrainTrackNode[])nodes.Clone();
        foreach (int i in Expand(nodes, indices))
            moved[i] = moved[i] with { Position = moved[i].Position + delta };
        return moved;
    }

    public static TrainTrackNode[] SetKind(TrainTrackNode[] nodes, IEnumerable<int> indices, int kind)
    {
        var changed = (TrainTrackNode[])nodes.Clone();
        foreach (int i in Expand(nodes, indices))
            changed[i] = changed[i] with { Kind = kind };
        return changed;
    }

    // A new point after index: halfway to the next one, or on beyond the end of an open track. Its index is index + 1.
    public static TrainTrackNode[] InsertAfter(TrainTrackNode[] nodes, int index)
    {
        if (nodes.Length == 0 || index < 0 || index >= nodes.Length)
            return nodes;
        var list = nodes.ToList();
        var here = nodes[index];
        Vector3 position;
        int kind;
        if (index + 1 < nodes.Length)
        {
            var next = nodes[index + 1];
            position = (here.Position + next.Position) / 2;
            kind = here.IsTunnel && next.IsTunnel ? 4 : 0;
        }
        else
        {
            // The end of an open track: as far again as the last stretch, between 5 and 50 m.
            var before = index > 0 ? nodes[index - 1].Position : here.Position - Vector3.UnitY;
            var step = here.Position - before;
            float length = Math.Clamp(step.Length(), 5f, 50f);
            position = here.Position + (step.LengthSquared() > 1e-6f ? Vector3.Normalize(step) : Vector3.UnitY) * length;
            kind = here.IsTunnel ? 4 : 0;
        }
        list.Insert(index + 1, new TrainTrackNode(position, kind));
        return [.. list];
    }

    // The points left, null when too few would be left to make a track.
    public static TrainTrackNode[]? Delete(TrainTrackNode[] nodes, IEnumerable<int> indices)
    {
        bool loop = IsLoop(nodes);
        var gone = Expand(nodes, indices);
        var kept = nodes.Where((_, i) => !gone.Contains(i)).ToList();
        if (loop)
        {
            // The loop closes again on its new first point, with at least 3 others.
            if (kept.Count > 1 && Vector3.DistanceSquared(kept[0].Position, kept[^1].Position) < 0.01f)
                kept.RemoveAt(kept.Count - 1);
            if (kept.Count < 3)
                return null;
            kept.Add(kept[0]);
        }
        else if (kept.Count < MinPoints)
        {
            return null;
        }
        return [.. kept];
    }
}
