using System.Numerics;
using NodeRunner.Data.NavMeshes;
using Xunit;

namespace NodeRunner.Tests;

public sealed class NavMeshGeneratorTests
{
    // Two triangles per quad.
    private static void Quad(List<Vector3> list, Vector3 a, Vector3 b, Vector3 c, Vector3 d) => list.AddRange([a, b, c, a, c, d]);

    // A floor of 20 x 20 m at height 5 and a block of 4 x 4 x 3 m in its middle.
    private static List<Vector3> FloorWithBlock()
    {
        var t = new List<Vector3>();
        Quad(t, new(0, 0, 5), new(20, 0, 5), new(20, 20, 5), new(0, 20, 5));
        Vector3[] c = [new(8, 8, 5), new(12, 8, 5), new(12, 12, 5), new(8, 12, 5)];
        var up = new Vector3(0, 0, 3);
        for (int i = 0; i < 4; i++)
            Quad(t, c[i], c[(i + 1) % 4], c[(i + 1) % 4] + up, c[i] + up);
        Quad(t, c[0] + up, c[1] + up, c[2] + up, c[3] + up);
        return t;
    }

    private static float Area(IReadOnlyList<Vector3> p)
    {
        float sum = 0;
        for (int i = 0; i < p.Count; i++)
            sum += p[i].X * p[(i + 1) % p.Count].Y - p[(i + 1) % p.Count].X * p[i].Y;
        return sum / 2;
    }

    [Fact]
    public void The_floor_around_a_block_is_covered_and_the_block_left_out()
    {
        IReadOnlyList<Vector3>[] region = [[new(2, 2, 5), new(18, 2, 5), new(18, 18, 5), new(2, 18, 5)]];
        var pieces = NavMeshGenerator.Generate(FloorWithBlock(), region);

        Assert.NotEmpty(pieces);
        Assert.All(pieces, p => Assert.True(Area(p.Corners) > 0));
        // The floor at 5 m, and the block's roof (8 m), a floor of its own.
        Assert.All(pieces.SelectMany(p => p.Corners), v => Assert.True(MathF.Abs(v.Z - 5) < 0.01f || MathF.Abs(v.Z - 8) < 0.01f));
        Assert.All(pieces.SelectMany(p => p.Corners), v => Assert.InRange(v.X, 2f - 1e-3f, 18f + 1e-3f));
        // No polygon goes through the block's walls (the hollow inside is a floor of its own, left out later as nothing
        // leads to it).
        foreach (var p in pieces.Where(p => p.Corners[0].Z < 6))
        {
            float x0 = p.Corners.Min(v => v.X), x1 = p.Corners.Max(v => v.X), y0 = p.Corners.Min(v => v.Y), y1 = p.Corners.Max(v => v.Y);
            foreach (float wall in (float[])[8, 12])
            {
                Assert.False(x0 < wall - 0.01f && x1 > wall + 0.01f && y1 > 8 && y0 < 12);
                Assert.False(y0 < wall - 0.01f && y1 > wall + 0.01f && x1 > 8 && x0 < 12);
            }
        }
        float outside = pieces.Where(p => p.Corners[0].Z < 6 && p.Corners.All(v => v.X <= 8.01f || v.X >= 11.99f || v.Y <= 8.01f || v.Y >= 11.99f))
            .Sum(p => Area(p.Corners));
        Assert.InRange(outside, 16 * 16 - 5f * 5f, 16 * 16 - 16);
        Assert.True(pieces.Count < 60, $"{pieces.Count} polygons");
    }

    [Fact]
    public void A_low_ceiling_leaves_no_floor()
    {
        var t = new List<Vector3>();
        Quad(t, new(0, 0, 0), new(10, 0, 0), new(10, 10, 0), new(0, 10, 0));
        Quad(t, new(0, 0, 1.2f), new(10, 0, 1.2f), new(10, 10, 1.2f), new(0, 10, 1.2f));
        IReadOnlyList<Vector3>[] region = [[new(1, 1, 0), new(9, 1, 0), new(9, 9, 0), new(1, 9, 0)]];
        // The slab on top is a floor of its own (headroom above it).
        Assert.All(NavMeshGenerator.Generate(t, region), p => Assert.Equal(1.2f, p.Corners[0].Z, 2));
    }

    [Fact]
    public void Sides_get_the_corners_of_the_sides_along_them()
    {
        IReadOnlyList<Vector3>[] polygons = [[new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0)]];
        var split = NavMeshStitch.SplitSides(polygons, [new(2, 0, 0), new(4, 1, 0.1f), new(9, 9, 0), new(2, 0.5f, 0)], 15);
        Assert.Equal(6, split[0].Count);
        Assert.Equal(new Vector3(2, 0, 0), split[0][1]);
        Assert.Equal(2f, NavMeshStitch.Overlap(new(0, 0, 0), new(4, 0, 0), new(6, 0, 0), new(2, 0, 0)), 3);
        Assert.Equal(0f, NavMeshStitch.Overlap(new(0, 0, 0), new(4, 0, 0), new(0, 1, 0), new(4, 1, 0)));
    }

    [Fact]
    public void Only_polygons_reached_from_the_navmesh_around_are_kept_and_joined_both_ways()
    {
        GeneratedPolygon[] pieces =
        [
            new([new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0)], 0),
            new([new(4, 0, 0), new(8, 0, 0), new(8, 4, 0), new(4, 4, 0)], 0),
            new([new(20, 0, 0), new(24, 0, 0), new(24, 4, 0), new(20, 4, 0)], 0),   // Shut in: nothing leads there.
        ];
        var outside = new NavMeshEdgeRef("navmesh[0][0].ynv", 7, 2);
        var plan = NodeRunner.App.World.NavStitching.Plan(pieces, [(outside, new Vector3(-0.0f, 6, 0), new Vector3(0, -2, 0))]);

        Assert.Equal([0, 1], plan.Kept);
        Assert.Contains(plan.Inside, l => l.From == 0 && l.To == 1);
        Assert.Contains(plan.Inside, l => l.From == 1 && l.To == 0);
        Assert.Single(plan.ToAround, l => l.From == 0 && l.Side == outside);
        Assert.Single(plan.FromAround, l => l.Side == outside && l.To == 0);
    }
}
