using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;

namespace NodeRunner.Data.Trains;

// A point of a train track, as in its .dat file: position and type (0 rail, 1 and 2 station stops, 4 in a tunnel,
// 5 station stop in a tunnel).
public sealed record TrainTrackNode(Vector3 Position, int Kind)
{
    public bool IsStation => Kind is 1 or 2 or 5;

    public bool IsTunnel => (Kind & 4) != 0;
}

// A track of traintracks.xml: its settings and its points in the order trains run along them.
public sealed class TrainTrack
{
    public int Number { get; init; }  // 1 for the first track of traintracks.xml.

    public string FileName { get; init; } = "";  // As written in traintracks.xml: "common:/data/levels/gta5/trains1.dat".

    public string ConfigName { get; init; } = "";  // Group of trains.xml: "freight_group", "metro_group".

    public bool IsPingPong { get; init; }  // Trains go back the other way at the end instead of looping.

    public bool StopsAtStations { get; init; }

    public bool MultiplayerStopsAtStations { get; init; }

    public float Speed { get; init; }

    public float BrakingDistance { get; init; }

    public List<TrainTrackNode> Nodes { get; } = [];

    // The game's tracks close their loop by repeating the first point at the end.
    public bool IsLoop => Nodes.Count > 2 && Vector3.DistanceSquared(Nodes[0].Position, Nodes[^1].Position) < 0.01f;

    public float Length
    {
        get
        {
            float length = 0;
            for (int i = 1; i < Nodes.Count; i++)
                length += Vector3.Distance(Nodes[i - 1].Position, Nodes[i].Position);
            return length;
        }
    }

    // Direction trains run at a point (towards the next one, from the previous one at the end).
    public Vector3 DirectionAt(int index)
    {
        if (Nodes.Count < 2)
            return Vector3.UnitY;
        int from = Math.Min(index, Nodes.Count - 2);
        var d = Nodes[from + 1].Position - Nodes[from].Position;
        return d.LengthSquared() > 1e-8f ? Vector3.Normalize(d) : Vector3.UnitY;
    }

    public string ShortName => Path.GetFileName(FileName.Replace('/', '\\'));

    public TrainTrackState State => new(IsPingPong, StopsAtStations, MultiplayerStopsAtStations, Speed, BrakingDistance, [.. Nodes]);

    // The same track (number, file, trains) with other settings and points.
    public TrainTrack With(TrainTrackState state)
    {
        var track = new TrainTrack
        {
            Number = Number,
            FileName = FileName,
            ConfigName = ConfigName,
            IsPingPong = state.IsPingPong,
            StopsAtStations = state.StopsAtStations,
            MultiplayerStopsAtStations = state.MultiplayerStopsAtStations,
            Speed = state.Speed,
            BrakingDistance = state.BrakingDistance,
        };
        track.Nodes.AddRange(state.Nodes);
        return track;
    }
}

// What can be changed on a track: its settings and its points.
public sealed record TrainTrackState(bool IsPingPong, bool StopsAtStations, bool MultiplayerStopsAtStations, float Speed, float BrakingDistance,
    TrainTrackNode[] Nodes)
{
    public bool Equals(TrainTrackState? other) => other is not null && IsPingPong == other.IsPingPong && StopsAtStations == other.StopsAtStations
        && MultiplayerStopsAtStations == other.MultiplayerStopsAtStations && Speed == other.Speed && BrakingDistance == other.BrakingDistance
        && Nodes.AsSpan().SequenceEqual(other.Nodes);

    public override int GetHashCode() => HashCode.Combine(IsPingPong, StopsAtStations, MultiplayerStopsAtStations, Speed, BrakingDistance, Nodes.Length);
}

// The train tracks of the game: traintracks.xml and the .dat file of each track, update.rpf's before common.rpf's.
public sealed class TrainTrackSet
{
    public const string ListFile = "traintracks.xml";
    private const string LevelFolder = @"data\levels\gta5\";

    public List<TrainTrack> Tracks { get; } = [];

    public List<string> Errors { get; } = [];

    public int NodeCount => Tracks.Sum(t => t.Nodes.Count);

    public TrainTrack? Track(int number) => Tracks.Find(t => t.Number == number);

    // The tracks with a project's changes (the unchanged ones are shared).
    public TrainTrackSet With(TrainEdits edits)
    {
        if (edits.IsEmpty)
            return this;
        var set = new TrainTrackSet();
        set.Errors.AddRange(Errors);
        foreach (var track in Tracks)
            set.Tracks.Add(edits.TryGet(track.Number, out var state) ? track.With(state) : track);
        return set;
    }

    // Archive paths of a "common:/..." device path: the update's copy first, then the base one.
    public static IEnumerable<string> PathsOf(string devicePath)
    {
        const string device = "common:/";
        string relative = devicePath.StartsWith(device, StringComparison.OrdinalIgnoreCase)
            ? devicePath[device.Length..].Replace('/', '\\')
            : LevelFolder + Path.GetFileName(devicePath.Replace('/', '\\'));
        yield return @"update\update.rpf\common\" + relative;
        yield return @"common.rpf\" + relative;
    }

    public static TrainTrackSet Load(Func<string, byte[]?> readFile)
    {
        var set = new TrainTrackSet();
        byte[]? Read(string devicePath, out string usedPath)
        {
            usedPath = devicePath;
            foreach (var path in PathsOf(devicePath))
            {
                if (readFile(path) is { } data)
                {
                    usedPath = path;
                    return data;
                }
            }
            return null;
        }

        var list = Read("common:/" + LevelFolder.Replace('\\', '/') + ListFile, out string listPath);
        if (list is null)
        {
            set.Errors.Add($"{ListFile} : fichier introuvable");
            return set;
        }
        List<TrainTrack> tracks;
        try
        {
            tracks = ReadList(list);
        }
        catch (XmlException ex)
        {
            set.Errors.Add($"{listPath} : {ex.Message}");
            return set;
        }
        foreach (var track in tracks)
        {
            if (Read(track.FileName, out string path) is not { } data)
            {
                set.Errors.Add($"{track.FileName} : fichier introuvable");
                continue;
            }
            int bad = ReadNodes(data, track.Nodes);
            if (bad > 0)
                set.Errors.Add($"{path} : {bad} ligne(s) illisible(s)");
            set.Tracks.Add(track);
        }
        return set;
    }

    // The tracks of a traintracks.xml, without their points.
    public static List<TrainTrack> ReadList(byte[] xml)
    {
        var document = new XmlDocument();
        using (var stream = new MemoryStream(xml))
            document.Load(stream);
        var tracks = new List<TrainTrack>();
        if (document.DocumentElement is not { } root)
            return tracks;
        foreach (XmlElement e in root.GetElementsByTagName("train_track"))
        {
            tracks.Add(new TrainTrack
            {
                Number = tracks.Count + 1,
                FileName = e.GetAttribute("filename").Trim(),
                ConfigName = e.GetAttribute("trainConfigName").Trim(),
                IsPingPong = Flag(e, "isPingPongTrack"),
                StopsAtStations = Flag(e, "stopsAtStations"),
                MultiplayerStopsAtStations = Flag(e, "MPstopsAtStations"),
                Speed = Number(e, "speed"),
                BrakingDistance = Number(e, "brakingDist"),
            });
        }
        return tracks;
    }

    // Points of a track file: a first line with their count, then "x y z type" per line. Returns the unreadable lines.
    public static int ReadNodes(byte[] data, List<TrainTrackNode> nodes)
    {
        int bad = 0;
        bool first = true;
        foreach (var raw in Encoding.UTF8.GetString(data).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (first)
            {
                first = false;
                if (!line.Contains(' '))
                    continue;  // The count.
            }
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && Float(parts[0], out float x) && Float(parts[1], out float y) && Float(parts[2], out float z)
                && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kind))
                nodes.Add(new TrainTrackNode(new Vector3(x, y, z), kind));
            else
                bad++;
        }
        return bad;
    }

    private static bool Float(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static bool Flag(XmlElement e, string name) =>
        string.Equals(e.GetAttribute(name).Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static float Number(XmlElement e, string name) =>
        Float(e.GetAttribute(name).Trim(), out float value) ? value : 0f;
}
