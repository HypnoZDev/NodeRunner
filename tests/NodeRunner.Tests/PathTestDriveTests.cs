using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.Paths;

namespace NodeRunner.Tests;

// The test car follows the links the way traffic would, on its lane, and says why it stops.
public class PathTestDriveTests
{
    private static PathNetwork Network(Vector3[] positions, (int From, int To, int Forward, int Back, byte Flags1, byte Extra)[] links,
        Func<int, byte>? nodeFlags2 = null)
    {
        var nodes = positions
            .Select((p, i) => new PathNode { Id = new(1, (ushort)i), Position = p, Flags2 = nodeFlags2?.Invoke(i) ?? 0 }).ToArray();
        var stored = new List<PathLink>();
        foreach (var node in nodes)
        {
            node.FirstLink = stored.Count;
            foreach (var (from, to, forward, back, flags1, extra) in links)
            {
                if (from == node.Id.NodeId)
                    stored.Add(Link(to, forward, back, flags1, extra));
                else if (to == node.Id.NodeId)
                    stored.Add(Link(from, back, forward, flags1, extra));
            }
            node.LinkCount = stored.Count - node.FirstLink;
        }
        var network = new PathNetwork();
        network.SetArea(new PathNodeArea { AreaId = 1, Nodes = nodes, Links = [.. stored], VehicleNodeCount = nodes.Length });
        return network;
    }

    // Nodes 0, 1, 2... 10 m apart on a line; links[i] = (from, to, lanes forward, lanes back), each stored both ways.
    private static PathNetwork Line(int count, params (int From, int To, int Forward, int Back)[] links) =>
        Network(Enumerable.Range(0, count).Select(i => new Vector3(i * 10f, 0f, 0f)).ToArray(),
            links.Select(l => (l.From, l.To, l.Forward, l.Back, (byte)0, (byte)0)).ToArray());

    private static PathLink Link(int target, int forward, int back, byte flags1 = 0, byte extra = 0) =>
        new(new(1, (ushort)target), 0, flags1, (byte)((forward << 5) | (back << 2) | extra), 10);

    private static readonly Vector3[] Square = [new(0, 0, 0), new(40, 0, 0), new(40, 40, 0), new(0, 40, 0)];

    private static PathNetwork Ring() => Network(Square, [(0, 1, 1, 1, 0, 0), (1, 2, 1, 1, 0, 0), (2, 3, 1, 1, 0, 0), (3, 0, 1, 1, 0, 0)]);

    private static PathTestDrive Drive(PathNetwork network, int start, float seconds = 30f)
    {
        var drive = new PathTestDrive();
        drive.Start(network, network.GetNode(new(1, (ushort)start))!);
        for (float t = 0f; t < seconds && drive.Stopped == PathTestDrive.Halt.None; t += 0.05f)
            drive.Advance(0.05f);
        return drive;
    }

    [Fact]
    public void Goes_to_the_end_of_the_road_and_does_not_turn_back()
    {
        var drive = Drive(Line(4, (0, 1, 1, 1), (1, 2, 1, 1), (2, 3, 1, 1)), 0);
        Assert.Equal(PathTestDrive.Halt.OnlyBack, drive.Stopped);
        Assert.Equal(new PathNodeId(1, 3), drive.StoppedAt!.Id);
        Assert.Equal(3, drive.Passed);
    }

    [Fact]
    public void Stops_on_a_link_without_a_lane_its_way()
    {
        // 1 -> 2 has lanes only from 2 to 1: the car cannot go on.
        var drive = Drive(Line(3, (0, 1, 1, 1), (1, 2, 0, 1)), 0);
        Assert.Equal(PathTestDrive.Halt.OnlyBack, drive.Stopped);
        Assert.Equal(new PathNodeId(1, 1), drive.StoppedAt!.Id);

        var oneWay = Drive(Line(2, (0, 1, 0, 1)), 0);
        Assert.Equal(PathTestDrive.Halt.DeadEnd, oneWay.Stopped);
        Assert.Equal(0, oneWay.Passed);
    }

    [Fact]
    public void Stops_where_the_next_area_is_not_loaded()
    {
        var network = Line(2, (0, 1, 1, 1));
        var area = network.GetArea(1)!;
        var last = area.Nodes[1];
        // Node 1 also leads to a node of area 7, which is not loaded.
        var links = area.Links.ToList();
        links.Insert(last.FirstLink + last.LinkCount, new PathLink(new(7, 0), 0, 0, 1 << 5, 10));
        last.LinkCount++;
        network.SetArea(new PathNodeArea { AreaId = 1, Nodes = area.Nodes, Links = links, VehicleNodeCount = 2 });

        var drive = Drive(network, 0);
        Assert.Equal(PathTestDrive.Halt.Unloaded, drive.Stopped);
    }

    [Fact]
    public void Drives_on_while_the_road_loops()
    {
        var drive = Drive(Ring(), 0, seconds: 40f);
        Assert.Equal(PathTestDrive.Halt.None, drive.Stopped);
        Assert.True(drive.Passed >= 3);
    }

    [Fact]
    public void Keeps_to_its_lane()
    {
        var straight = Enumerable.Range(0, 6).Select(i => new Vector3(i * 30f, 0f, 0f)).ToArray();
        (int, int, int, int, byte, byte)[] Road(byte flags1) => [.. Enumerable.Range(0, 5).Select(i => (i, i + 1, 1, 1, flags1, (byte)0))];

        // Two ways, no central reservation: half a lane to the right (-Y when going +X).
        var drive = Drive(Network(straight, Road(0)), 0, seconds: 2f);
        Assert.Equal(-2.7f, drive.Position.Y, 0.05f);

        // Single track (15): in the middle.
        var single = Drive(Network(straight, Road(0xF0)), 0, seconds: 2f);
        Assert.Equal(0f, single.Position.Y, 0.05f);

        // A 4 m central reservation: 2 m more.
        var divided = Drive(Network(straight, Road(0x40)), 0, seconds: 2f);
        Assert.Equal(-4.7f, divided.Position.Y, 0.05f);

        Assert.Equal(-2.7f, PathLanes.Centre(Link(1, 2, 0), 0), 0.01f);
        Assert.Equal(2.7f, PathLanes.Centre(Link(1, 2, 0), 1), 0.01f);

        // Bands drawn: two ways with a 4 m reservation, one way, single track.
        Assert.Equal([(2f, 7.4f), (-7.4f, -2f)], PathLanes.Bands(Link(1, 1, 1, 0x40)).ToArray());
        Assert.Equal([(-5.4f, 5.4f)], PathLanes.Bands(Link(1, 2, 0)).ToArray());
        Assert.Equal([(-2.7f, 2.7f)], PathLanes.Bands(Link(1, 1, 1, 0xF0)).ToArray());
    }

    [Fact]
    public void Takes_no_lane_change_nor_switched_off_node()
    {
        // From 1, a shortcut (lane change) to 3 and a link into the switched-off node 4: neither is taken.
        var points = new[] { new Vector3(0, 0, 0), new Vector3(30, 0, 0), new Vector3(60, 0, 0), new Vector3(60, 5, 0), new Vector3(30, 30, 0) };
        var network = Network(points, [(0, 1, 1, 1, 0, 0), (1, 2, 1, 1, 0, 0), (1, 3, 1, 1, 0, 0x02), (1, 4, 1, 1, 0, 0)],
            i => i == 4 ? (byte)0x80 : (byte)0);
        for (int run = 0; run < 10; run++)
            Assert.Equal(new PathNodeId(1, 2), Drive(network, 0).StoppedAt!.Id);

        // Only the switched-off node ahead: stops and says so.
        var alley = Network([new(0, 0, 0), new(30, 0, 0), new(60, 0, 0)], [(0, 1, 1, 1, 0, 0), (1, 2, 1, 1, 0, 0)], i => i == 2 ? (byte)0x80 : (byte)0);
        Assert.Equal(PathTestDrive.Halt.SwitchedOff, Drive(alley, 0).Stopped);
    }

    [Fact]
    public void Turns_smoothly_at_a_corner()
    {
        // Along the square, the car never jumps more than its own move between two steps.
        var drive = new PathTestDrive();
        var network = Ring();
        drive.Start(network, network.GetNode(new(1, 0))!);
        var last = drive.Position;
        for (int i = 0; i < 400; i++)
        {
            drive.Advance(0.05f);
            Assert.True(Vector3.Distance(last, drive.Position) < 26f * 0.05f + 0.3f);
            last = drive.Position;
        }
    }

    [Fact]
    public void Camera_follows_until_moved_by_hand()
    {
        var drive = Drive(Ring(), 0, seconds: 1f);
        var camera = new NodeRunner.Render.Camera { Position = new Vector3(500f, 500f, 50f) };
        drive.Following = true;
        drive.Follow(camera, 0.05f);
        Assert.True(Vector3.Distance(camera.Position, drive.Position) < 15f);
        drive.Advance(0.05f);
        drive.Follow(camera, 0.05f);
        Assert.True(drive.Following);

        camera.Position += new Vector3(1f, 0f, 0f);
        drive.Follow(camera, 0.05f);
        Assert.False(drive.Following);
    }
}
