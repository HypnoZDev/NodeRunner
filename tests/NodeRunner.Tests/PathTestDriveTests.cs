using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.Paths;

namespace NodeRunner.Tests;

// The test car follows the links the way traffic would, and says why it stops.
public class PathTestDriveTests
{
    // Nodes 0, 1, 2... 10 m apart on a line; links[i] = (from, to, lanes forward, lanes back), each stored both ways.
    private static PathNetwork Line(int count, params (int From, int To, int Forward, int Back)[] links)
    {
        var nodes = Enumerable.Range(0, count)
            .Select(i => new PathNode { Id = new(1, (ushort)i), Position = new Vector3(i * 10f, 0f, 0f) }).ToArray();
        var stored = new List<PathLink>();
        foreach (var node in nodes)
        {
            node.FirstLink = stored.Count;
            foreach (var (from, to, forward, back) in links)
            {
                if (from == node.Id.NodeId)
                    stored.Add(Link(to, forward, back));
                else if (to == node.Id.NodeId)
                    stored.Add(Link(from, back, forward));
            }
            node.LinkCount = stored.Count - node.FirstLink;
        }
        var network = new PathNetwork();
        network.SetArea(new PathNodeArea { AreaId = 1, Nodes = nodes, Links = [.. stored], VehicleNodeCount = count });
        return network;
    }

    private static PathLink Link(int target, int forward, int back) =>
        new(new(1, (ushort)target), 0, 0, (byte)((forward << 5) | (back << 2)), 10);

    private static PathTestDrive Drive(PathNetwork network, int start, float seconds = 20f)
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
    public void Camera_follows_until_moved_by_hand()
    {
        var drive = Drive(Line(4, (0, 1, 1, 1), (1, 2, 1, 1), (2, 3, 1, 1), (3, 0, 1, 1)), 0, seconds: 1f);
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

    [Fact]
    public void Drives_on_while_the_road_loops()
    {
        // A ring of 4 nodes: it never stops.
        var drive = Drive(Line(4, (0, 1, 1, 1), (1, 2, 1, 1), (2, 3, 1, 1), (3, 0, 1, 1)), 0, seconds: 10f);
        Assert.Equal(PathTestDrive.Halt.None, drive.Stopped);
        Assert.True(drive.Passed >= 3);
    }
}
