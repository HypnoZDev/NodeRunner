using System.Numerics;
using System.Text;
using NodeRunner.Data.Trains;

namespace NodeRunner.Tests;

public class TrainTracksTests
{
    private const string List = """
        <?xml version = "1.0" encoding = "UTF-8"?>
        <train_tracks version = "1">
            <train_track filename="common:/data/levels/gta5/trains1.dat" trainConfigName="freight_group"
                isPingPongTrack="false" stopsAtStations="false" MPstopsAtStations="true" speed="15" brakingDist="20"/>
            <train_track filename="common:/data/levels/gta5/trains4.dat" trainConfigName="metro_group"
                isPingPongTrack="true" stopsAtStations="true" MPstopsAtStations="true" speed="8" brakingDist="10"/>
        </train_tracks>
        """;

    [Fact]
    public void Load_ReadsTheListAndPrefersTheUpdatesCopy()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"common.rpf\data\levels\gta5\traintracks.xml"] = List,
            [@"common.rpf\data\levels\gta5\trains1.dat"] = "3\n0 0 10 0 \n10 0 10 1 \n0 0 10 0 \n",
            [@"common.rpf\data\levels\gta5\trains4.dat"] = "1\n5 5 5 0\n",
            [@"update\update.rpf\common\data\levels\gta5\trains4.dat"] = "2\n1 2 -3.5 4\n1 12 -3.5 5\n",
        };
        var set = TrainTrackSet.Load(path => files.TryGetValue(path, out var text) ? Encoding.UTF8.GetBytes(text) : null);

        Assert.Empty(set.Errors);
        Assert.Equal(2, set.Tracks.Count);
        var freight = set.Tracks[0];
        Assert.Equal(1, freight.Number);
        Assert.Equal("freight_group", freight.ConfigName);
        Assert.False(freight.StopsAtStations);
        Assert.True(freight.MultiplayerStopsAtStations);
        Assert.Equal(15f, freight.Speed);
        Assert.Equal(20f, freight.BrakingDistance);
        Assert.Equal(3, freight.Nodes.Count);
        Assert.True(freight.IsLoop);
        Assert.True(freight.Nodes[1].IsStation);
        Assert.Equal(20f, freight.Length, 3);

        var metro = set.Tracks[1];
        Assert.True(metro.IsPingPong);
        Assert.Equal(2, metro.Nodes.Count);
        Assert.Equal(new Vector3(1, 2, -3.5f), metro.Nodes[0].Position);
        Assert.True(metro.Nodes[0].IsTunnel);
        Assert.False(metro.Nodes[0].IsStation);
        Assert.True(metro.Nodes[1].IsStation && metro.Nodes[1].IsTunnel);
        Assert.Equal(Vector3.UnitY, metro.DirectionAt(1));
    }

    [Fact]
    public void Load_ReportsMissingFilesAndBadLines()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"common.rpf\data\levels\gta5\traintracks.xml"] = List,
            [@"common.rpf\data\levels\gta5\trains1.dat"] = "2\n0 0 0 0\nnot a point\n",
        };
        var set = TrainTrackSet.Load(path => files.TryGetValue(path, out var text) ? Encoding.UTF8.GetBytes(text) : null);

        Assert.Single(set.Tracks);
        Assert.Single(set.Tracks[0].Nodes);
        Assert.Equal(2, set.Errors.Count);
    }
}
