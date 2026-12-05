using System.Numerics;

namespace NodeRunner.Editor;

// Sticking an object to another while moving it: the corners, edge middles and face centres of the objects' boxes
// are the points that can meet.
public static class AnchorSnap
{
    // The 27 points of a box (corners, edge middles, face centres, centre), placed by transform.
    public static Vector3[] Anchors(Vector3 min, Vector3 max, Matrix4x4 transform)
    {
        var points = new Vector3[27];
        int n = 0;
        for (int z = 0; z < 3; z++)
            for (int y = 0; y < 3; y++)
                for (int x = 0; x < 3; x++)
                {
                    var local = new Vector3(Mix(min.X, max.X, x), Mix(min.Y, max.Y, y), Mix(min.Z, max.Z, z));
                    points[n++] = Vector3.Transform(local, transform);
                }
        return points;
    }

    private static float Mix(float a, float b, int step) => step switch { 0 => a, 1 => (a + b) * 0.5f, _ => b };

    // The move that brings source onto target, kept on the dragged handle: along its axis, or in its plane.
    public static Vector3 Move(Vector3 source, Vector3 target, Vector3? axis, Vector3? planeNormal)
    {
        var move = target - source;
        if (axis is { } a)
            return a * Vector3.Dot(move, a);
        if (planeNormal is { } normal)
            return move - normal * Vector3.Dot(move, normal);
        return move;
    }
}
