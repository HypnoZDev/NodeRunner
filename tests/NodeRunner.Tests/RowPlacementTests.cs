using System.Numerics;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

public class RowPlacementTests
{
    // A fence module 2.5 m long, its origin off-centre (0.3 m from one end, 0.1 m off the middle).
    private static readonly Vector3 Min = new(-0.3f, -0.2f, 0f);
    private static readonly Vector3 Max = new(2.2f, 0f, 1.5f);

    private static Vector3 End(RowPlacement.Module m, bool start) =>
        m.Position + Vector3.Transform(new Vector3(start ? Min.X : Max.X, (Min.Y + Max.Y) * 0.5f, Min.Z), m.Orientation);

    [Fact]
    public void Twelve_modules_on_a_slope_join_within_a_centimetre()
    {
        float Ground(Vector3 p) => 0.2f * p.X + 0.05f * p.Y;
        // Standing on the ground at its end.
        var first = new Vector3(0f, 0f, Ground(new Vector3(Max.X, -0.1f, 0f)));
        var target = new Vector3(31.6f, 0f, 0f);
        var row = RowPlacement.Build(first, Quaternion.Identity, Vector3.One, Min, Max, target, 0f, p => Ground(p))!;

        Assert.Equal(0, row.Axis);
        Assert.Equal(2.5f, row.Step, 3);
        Assert.Equal(12, row.Modules.Count);
        // The first copy starts where the module ends.
        Assert.True(Vector3.Distance(End(row.Modules[0], start: true), first + new Vector3(Max.X, -0.1f, 0f)) < 0.01f);
        for (int i = 1; i < row.Modules.Count; i++)
            Assert.True(Vector3.Distance(End(row.Modules[i - 1], start: false), End(row.Modules[i], start: true)) < 0.01f);
        // Each seam stays on the ground.
        foreach (var m in row.Modules)
        {
            var seam = End(m, start: false);
            Assert.True(MathF.Abs(seam.Z - Ground(seam)) < 0.05f);
        }
    }

    [Fact]
    public void Without_ground_the_row_stays_level_and_says_what_is_left()
    {
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        // Turned a quarter: the module's X axis points to +Y in the world.
        var row = RowPlacement.Build(new Vector3(10f, 0f, 5f), turned, Vector3.One, Min, Max, new Vector3(10f, 12f, 0f), 0f, null)!;
        Assert.Equal(4, row.Modules.Count);
        Assert.All(row.Modules, m => Assert.Equal(5f, End(m, start: true).Z, 3));
        Assert.Equal(12f - 2.2f - 4 * 2.5f, row.Remaining, 2);
    }

    [Fact]
    public void A_target_behind_extends_from_the_other_end()
    {
        var row = RowPlacement.Build(Vector3.Zero, Quaternion.Identity, Vector3.One, Min, Max, new Vector3(-6f, 0f, 0f), 0f, null)!;
        Assert.Equal(2, row.Modules.Count);
        // Copies keep the module's facing: the first one ends where the module starts.
        Assert.True(Vector3.Distance(End(row.Modules[0], start: false), new Vector3(Min.X, -0.1f, 0f)) < 0.01f);
        Assert.True(Vector3.Distance(End(row.Modules[1], start: false), End(row.Modules[0], start: true)) < 0.01f);
    }

    [Fact]
    public void A_corner_turns_the_copies_around_the_seam()
    {
        var row = RowPlacement.Build(Vector3.Zero, Quaternion.Identity, Vector3.One, Min, Max, new Vector3(2.2f, 7.6f, 0f), 90f, null)!;
        Assert.Equal(3, row.Modules.Count);
        var seam = new Vector3(Max.X, -0.1f, 0f);
        Assert.True(Vector3.Distance(End(row.Modules[0], start: true), seam) < 0.01f);
        Assert.True(Vector3.Distance(End(row.Modules[2], start: false), seam + new Vector3(0f, 7.5f, 0f)) < 0.01f);
    }

    [Fact]
    public void A_module_along_its_Y_axis_is_measured_on_Y()
    {
        var min = new Vector3(-0.1f, -1f, 0f);
        var max = new Vector3(0.1f, 3f, 2f);
        var row = RowPlacement.Build(Vector3.Zero, Quaternion.Identity, Vector3.One, min, max, new Vector3(0f, 15f, 0f), 0f, null)!;
        Assert.Equal(1, row.Axis);
        Assert.Equal(3, row.Modules.Count);
        Assert.Equal(4f, row.Modules[0].Position.Y, 3);
    }
}
