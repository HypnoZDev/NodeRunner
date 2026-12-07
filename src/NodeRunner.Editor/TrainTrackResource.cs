using System.Globalization;
using System.Text;
using NodeRunner.Data.Trains;

namespace NodeRunner.Editor;

// The changed train tracks in a FiveM resource. FiveM's TRAINTRACK_FILE adds tracks after the game's 12 instead of
// replacing them: each changed track goes in as a new one, and a client script moves the game's trains from the
// original track to its copy (and back when the resource stops).
public static class TrainTrackResource
{
    public const string ListFileName = "traintracks.xml";

    public const string ScriptName = "noderunner_trains.lua";

    public const string Folder = "trains";

    public const int GameTrackCount = 12;

    // The game's trains run on these tracks (0-based ids: trains1.dat and the metro, trains4.dat); the others are mission tracks.
    public static readonly int[] AmbientTracks = [0, 3];

    // Every 2 minutes, as the game's scripts ask.
    private const int SpawnFrequency = 120000;

    public static string DatFileName(TrainTrack track) => $"{Folder}/nr_trains{track.Number}.dat";

    public static bool HasTrains(TrainTrack track) => AmbientTracks.Contains(track.Number - 1);

    // The files of the resource (path in the resource, text). resourceName: the folder's name, in the game's paths.
    public static List<(string Path, string Text)> Files(string resourceName, IReadOnlyList<TrainTrack> tracks)
    {
        var files = new List<(string, string)> { (ListFileName, List(resourceName, tracks)), (ScriptName, Script(tracks)) };
        foreach (var track in tracks)
            files.Add((DatFileName(track), Points(track)));
        return files;
    }

    public static string List(string resourceName, IReadOnlyList<TrainTrack> tracks)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version = \"1.0\" encoding = \"UTF-8\"?>\r\n");
        sb.Append("<!-- ").Append(FiveMResource.GeneratedMarker[3..].Trim()).Append(": changed tracks, added after the game's ")
            .Append(GameTrackCount).Append(" (see ").Append(ScriptName).Append("). -->\r\n");
        sb.Append("<train_tracks version = \"1\">\r\n");
        foreach (var track in tracks)
        {
            sb.Append("\t<train_track\r\n");
            sb.Append("\t\tfilename=\"resources:/").Append(resourceName).Append('/').Append(DatFileName(track)).Append("\"\r\n");
            sb.Append("\t\ttrainConfigName=\"").Append(track.ConfigName).Append("\"\r\n");
            sb.Append("\t\tisPingPongTrack=\"").Append(Flag(track.IsPingPong)).Append("\"\r\n");
            sb.Append("\t\tstopsAtStations=\"").Append(Flag(track.StopsAtStations)).Append("\"\r\n");
            sb.Append("\t\tMPstopsAtStations=\"").Append(Flag(track.MultiplayerStopsAtStations)).Append("\"\r\n");
            sb.Append("\t\tspeed=\"").Append(Number(track.Speed)).Append("\"\r\n");
            sb.Append("\t\tbrakingDist=\"").Append(Number(track.BrakingDistance)).Append("\"/>\r\n");
        }
        sb.Append("</train_tracks>\r\n");
        return sb.ToString();
    }

    // As the game's .dat: the number of points, then "x y z type" per point.
    public static string Points(TrainTrack track)
    {
        var sb = new StringBuilder();
        sb.Append(track.Nodes.Count).Append("\r\n");
        foreach (var node in track.Nodes)
        {
            var p = node.Position;
            sb.Append(Number(p.X)).Append(' ').Append(Number(p.Y)).Append(' ').Append(Number(p.Z)).Append(' ')
                .Append(node.Kind.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        return sb.ToString();
    }

    public static string Script(IReadOnlyList<TrainTrack> tracks)
    {
        var sb = new StringBuilder();
        sb.Append(FiveMResource.GeneratedMarker).Append('\n');
        sb.Append("-- The changed tracks are added after the game's ones: the game's trains are moved from each original track to\n");
        sb.Append("-- its copy, and back when the resource stops.\n");
        sb.Append('\n');
        sb.Append("-- Id of this resource's first track: ").Append(GameTrackCount).Append(" when no other resource adds tracks before it.\n");
        sb.Append("local FirstTrack = ").Append(GameTrackCount).Append('\n');
        sb.Append('\n');
        sb.Append("-- original: the game's track (0-based id); trains: whether the game runs trains on it.\n");
        sb.Append("local Tracks = {\n");
        foreach (var track in tracks)
            sb.Append("    { original = ").Append(track.Number - 1).Append(", trains = ").Append(HasTrains(track) ? "true" : "false").Append(" },\n");
        sb.Append("}\n");
        sb.Append('\n');
        sb.Append("CreateThread(function()\n");
        sb.Append("    for i, track in ipairs(Tracks) do\n");
        sb.Append("        local copy = FirstTrack + i - 1\n");
        sb.Append("        if track.trains then\n");
        sb.Append("            SwitchTrainTrack(track.original, false)\n");
        sb.Append("            SwitchTrainTrack(copy, true)\n");
        sb.Append("            SetTrainTrackSpawnFrequency(copy, ").Append(SpawnFrequency).Append(")\n");
        sb.Append("        end\n");
        sb.Append("    end\n");
        sb.Append("    SetRandomTrains(true)\n");
        sb.Append("end)\n");
        sb.Append('\n');
        sb.Append("AddEventHandler('onResourceStop', function(resource)\n");
        sb.Append("    if resource ~= GetCurrentResourceName() then\n");
        sb.Append("        return\n");
        sb.Append("    end\n");
        sb.Append("    for i, track in ipairs(Tracks) do\n");
        sb.Append("        if track.trains then\n");
        sb.Append("            SwitchTrainTrack(FirstTrack + i - 1, false)\n");
        sb.Append("            SwitchTrainTrack(track.original, true)\n");
        sb.Append("            SetTrainTrackSpawnFrequency(track.original, ").Append(SpawnFrequency).Append(")\n");
        sb.Append("        end\n");
        sb.Append("    end\n");
        sb.Append("end)\n");
        return sb.ToString();
    }

    // Other resources of a server that add train tracks (they change the ids of this resource's tracks).
    public static List<string> OtherTrackResources(string root, IReadOnlyCollection<string> ownResourceFolders)
    {
        var found = new List<string>();
        if (!Directory.Exists(root))
            return found;
        var own = ownResourceFolders.Select(f => Path.GetFullPath(f).TrimEnd('\\', '/') + Path.DirectorySeparatorChar).ToList();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.lua", options))
            {
                string name = Path.GetFileName(file);
                if (!name.Equals(FiveMResource.ManifestFileName, StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("__resource.lua", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (own.Any(o => file.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (File.ReadAllText(file).Contains("TRAINTRACK_FILE", StringComparison.OrdinalIgnoreCase))
                    found.Add(Path.GetDirectoryName(file)!);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return found;
    }

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Number(float value) => value.ToString("0.0#####", CultureInfo.InvariantCulture);
}
