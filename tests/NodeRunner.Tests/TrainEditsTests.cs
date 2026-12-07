using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Trains;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class TrainEditsTests
{
    private static TrainTrackNode N(float x, int kind = 0) => new(new Vector3(x, 0, 10), kind);

    // 0, 10, 20, 30, then the first point again.
    private static TrainTrackNode[] Loop() => [N(0), N(10), N(20, 1), N(30, 4), N(0)];

    private static TrainTrackNode[] Open() => [N(0), N(10), N(20)];

    [Fact]
    public void Moving_the_first_point_of_a_loop_keeps_it_closed()
    {
        var moved = TrainTrackEditing.Move(Loop(), [0], new Vector3(0, 5, 0));
        Assert.Equal(new Vector3(0, 5, 10), moved[0].Position);
        Assert.Equal(moved[0].Position, moved[^1].Position);
        Assert.Equal(new Vector3(10, 0, 10), moved[1].Position);
    }

    [Fact]
    public void The_closing_point_is_selected_as_the_first()
    {
        Assert.Equal(0, TrainTrackEditing.Canonical(Loop(), 4));
        Assert.Equal(2, TrainTrackEditing.Canonical(Open(), 2));
    }

    [Fact]
    public void A_point_goes_halfway_or_beyond_the_end()
    {
        var middle = TrainTrackEditing.InsertAfter(Open(), 0);
        Assert.Equal(4, middle.Length);
        Assert.Equal(new Vector3(5, 0, 10), middle[1].Position);

        var end = TrainTrackEditing.InsertAfter(Open(), 2);
        Assert.Equal(new Vector3(30, 0, 10), end[3].Position);

        // Between two tunnel points, the new one is in the tunnel too.
        var tunnel = TrainTrackEditing.InsertAfter([N(0, 4), N(10, 4)], 0);
        Assert.Equal(4, tunnel[1].Kind);
    }

    [Fact]
    public void Deleting_the_first_point_of_a_loop_closes_it_on_the_next()
    {
        var left = TrainTrackEditing.Delete(Loop(), [0]);
        Assert.NotNull(left);
        Assert.Equal([N(10), N(20, 1), N(30, 4), N(10)], left);
        Assert.True(TrainTrackEditing.IsLoop(left));
    }

    [Fact]
    public void A_track_keeps_enough_points()
    {
        Assert.Null(TrainTrackEditing.Delete(Open(), [0, 1]));
        Assert.Null(TrainTrackEditing.Delete(Loop(), [1, 2]));
        Assert.NotNull(TrainTrackEditing.Delete(Open(), [1]));
    }

    [Fact]
    public void Kind_changes_both_ends_of_a_loop()
    {
        var changed = TrainTrackEditing.SetKind(Loop(), [0], 4);
        Assert.Equal(4, changed[0].Kind);
        Assert.Equal(4, changed[^1].Kind);
    }

    private static TrainTrackState State(TrainTrackNode[] nodes) => new(false, true, true, 8f, 10f, nodes);

    [Fact]
    public void Changes_are_kept_in_the_project_file()
    {
        var edits = new TrainEdits();
        edits.Set(4, State(Loop()) with { Speed = 12.5f, IsPingPong = true });
        var read = TrainEdits.FromJson(edits.ToJson(_ => "trains4.dat"));

        Assert.True(read.TryGet(4, out var state));
        Assert.Equal(State(Loop()) with { Speed = 12.5f, IsPingPong = true }, state);
        Assert.False(read.TryGet(1, out _));
    }

    [Fact]
    public void The_shown_tracks_take_the_changes()
    {
        var game = new TrainTrackSet();
        var track = new TrainTrack { Number = 1, FileName = "common:/data/levels/gta5/trains1.dat", ConfigName = "freight_group", Speed = 8f };
        track.Nodes.AddRange(Open());
        game.Tracks.Add(track);
        var edits = new TrainEdits();
        Assert.Same(game, game.With(edits));

        edits.Set(1, track.State with { Nodes = TrainTrackEditing.InsertAfter(track.State.Nodes, 0), Speed = 20f });
        var shown = game.With(edits).Track(1)!;
        Assert.Equal(4, shown.Nodes.Count);
        Assert.Equal(20f, shown.Speed);
        Assert.Equal("freight_group", shown.ConfigName);
        Assert.Equal(3, track.Nodes.Count);
    }

    [Fact]
    public void Exported_tracks_read_back_as_the_games()
    {
        var game = new TrainTrack { Number = 4, FileName = "common:/data/levels/gta5/trains4.dat", ConfigName = "metro_group", Speed = 8.5f,
            BrakingDistance = 10f, IsPingPong = false, StopsAtStations = true, MultiplayerStopsAtStations = true };
        game.Nodes.AddRange(Loop());
        var track = game.With(game.State with { Nodes = TrainTrackEditing.Move(game.State.Nodes, [1], new Vector3(0.125f, -3.5f, 1f)) });
        var files = TrainTrackResource.Files("my_map", [track]).ToDictionary(f => f.Path, f => f.Text);

        var list = TrainTrackSet.ReadList(System.Text.Encoding.UTF8.GetBytes(files[TrainTrackResource.ListFileName]));
        var read = Assert.Single(list);
        Assert.Equal("resources:/my_map/trains/nr_trains4.dat", read.FileName);
        Assert.Equal("metro_group", read.ConfigName);
        Assert.Equal(8.5f, read.Speed);
        Assert.True(read.StopsAtStations);
        Assert.False(read.IsPingPong);

        var nodes = new List<TrainTrackNode>();
        Assert.Equal(0, TrainTrackSet.ReadNodes(System.Text.Encoding.UTF8.GetBytes(files["trains/nr_trains4.dat"]), nodes));
        Assert.Equal(track.Nodes, nodes);

        // The metro has trains: the script moves them onto the copy (id 12), and back at the stop.
        string script = files[TrainTrackResource.ScriptName];
        Assert.Contains("local FirstTrack = 12", script);
        Assert.Contains("{ original = 3, trains = true }", script);

        string manifest = FiveMResource.BuildManifest("a", "1", [], trainFiles: [.. files.Keys]);
        Assert.Contains("data_file 'TRAINTRACK_FILE' 'traintracks.xml'", manifest);
        Assert.Contains("    'trains/nr_trains4.dat',", manifest);
        Assert.Contains("client_script 'noderunner_trains.lua'", manifest);
        Assert.DoesNotContain("    'noderunner_trains.lua',", manifest);
    }

    [Fact]
    public void Codec_shares_a_track_change()
    {
        var mine = new TrainEdits();
        var after = State(TrainTrackEditing.Move(Loop(), [2], new Vector3(0, 0, 3)));
        var edit = new TrainTrackEdit(mine, 4, null, after, "voie 4 : déplacer le point 2");
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var library = new MapLibrary();
        var theirs = new TrainEdits();
        var received = codecs.Apply(codecs.Encode(edit, library), new EditContext { Library = library, Trains = theirs });

        Assert.True(theirs.TryGet(4, out var shared));
        Assert.Equal(after, shared);
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }
}
