using System.Numerics;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

public class AnchorSnapTests
{
    [Fact]
    public void Anchors_AreCornersEdgeMiddlesFaceCentresAndCentre()
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var place = new Placement(new Vector3(10f, 0f, 0f), turn, Vector3.One);
        var anchors = AnchorSnap.Anchors(new Vector3(-1f, -0.5f, 0f), new Vector3(1f, 0.5f, 2f), place.Transform);

        Assert.Equal(27, anchors.Length);
        Assert.Equal(27, anchors.Select(p => (MathF.Round(p.X, 3), MathF.Round(p.Y, 3), MathF.Round(p.Z, 3))).Distinct().Count());
        // Turned a quarter: the box's 2 m long side lies along Y.
        Assert.Contains(anchors, p => Vector3.Distance(p, new Vector3(10.5f, 1f, 0f)) < 1e-4f);
        Assert.Contains(anchors, p => Vector3.Distance(p, new Vector3(10f, 0f, 1f)) < 1e-4f);
    }

    [Fact]
    public void Move_StaysOnTheDraggedHandle()
    {
        var source = new Vector3(0f, 0f, 0f);
        var target = new Vector3(2f, 3f, 4f);
        Assert.Equal(target, AnchorSnap.Move(source, target, null, null));
        Assert.Equal(new Vector3(2f, 0f, 0f), AnchorSnap.Move(source, target, Vector3.UnitX, null));
        Assert.Equal(new Vector3(2f, 3f, 0f), AnchorSnap.Move(source, target, null, Vector3.UnitZ));
    }

    [Fact]
    public void TwoCountersSideBySide_MeetWithoutGap()
    {
        // A 1.5 m counter, its origin off-centre; the moved one, turned, brought to the first one's corner.
        var (min, max) = (new Vector3(-0.2f, -0.3f, 0f), new Vector3(1.3f, 0.3f, 0.9f));
        var still = new Placement(new Vector3(5f, 5f, 1f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f), Vector3.One);
        var moved = new Placement(new Vector3(9f, 2f, 1f), still.Orientation, Vector3.One);
        var target = AnchorSnap.Anchors(min, max, still.Transform)[2];                        // Corner max X, min Y, bottom.
        var source = AnchorSnap.Anchors(min, max, moved.Transform)[0];                        // Corner min X, min Y, bottom.
        var after = moved with { Position = moved.Position + AnchorSnap.Move(source, target, null, Vector3.UnitZ) };

        Assert.True(Vector3.Distance(AnchorSnap.Anchors(min, max, after.Transform)[0], target) < 0.001f);
    }
}
