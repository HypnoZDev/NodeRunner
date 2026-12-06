using System.Numerics;

namespace NodeRunner.Data.NavMeshes;

// Joining new navmesh polygons to each other and to the polygons around: sides that lie along each other are links.
public static class NavMeshStitch
{
    private const float Across = 0.03f;   // Metres off the line, seen from above.
    private const float Height = 0.5f;    // Metres apart in height.

    // The polygons with a corner added wherever a given point lies inside one of their sides, so each piece of side
    // faces one polygon only (up to maxCorners corners).
    public static List<List<Vector3>> SplitSides(IReadOnlyList<IReadOnlyList<Vector3>> polygons, IReadOnlyCollection<Vector3> points, int maxCorners)
    {
        var result = new List<List<Vector3>>();
        foreach (var polygon in polygons)
        {
            var split = new List<Vector3>();
            for (int k = 0; k < polygon.Count; k++)
            {
                var a = polygon[k];
                var b = polygon[(k + 1) % polygon.Count];
                split.Add(a);
                var inside = new List<(float T, Vector3 P)>();
                foreach (var p in points)
                {
                    if (Along(p, a, b) is { } t && t > 0.001f && t < 0.999f && Vector2.Distance(Flat(p), Flat(a)) > 0.02f
                        && Vector2.Distance(Flat(p), Flat(b)) > 0.02f)
                        inside.Add((t, Vector3.Lerp(a, b, t)));
                }
                foreach (var (_, p) in inside.OrderBy(i => i.T))
                {
                    if (Vector2.Distance(Flat(split[^1]), Flat(p)) > 0.02f)
                        split.Add(p);
                }
            }
            result.Add(split.Count <= maxCorners ? split : [.. polygon]);
        }
        return result;
    }

    // Where p lies along a-b (0..1), when it is on that side (seen from above, and near it in height).
    public static float? Along(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = Flat(b) - Flat(a);
        float length = ab.Length();
        if (length < 0.01f)
            return null;
        var ap = Flat(p) - Flat(a);
        float t = Vector2.Dot(ap, ab) / (length * length);
        if (t < -Across / length || t > 1 + Across / length)
            return null;
        float off = MathF.Abs(ab.X * ap.Y - ab.Y * ap.X) / length;
        if (off > Across || MathF.Abs(a.Z + (b.Z - a.Z) * Math.Clamp(t, 0, 1) - p.Z) > Height)
            return null;
        return Math.Clamp(t, 0, 1);
    }

    // How long a-b and c-d run along each other (0 when they do not).
    public static float Overlap(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        if (Along(c, a, b) is null && Along(d, a, b) is null && Along(a, c, d) is null && Along(b, c, d) is null)
            return 0;
        var ab = Flat(b) - Flat(a);
        float length = ab.Length();
        if (length < 0.01f)
            return 0;
        var dir = ab / length;
        // Both lines must be the same one.
        if (Distance(Flat(c), Flat(a), dir) > Across || Distance(Flat(d), Flat(a), dir) > Across)
            return 0;
        float tc = Vector2.Dot(Flat(c) - Flat(a), dir), td = Vector2.Dot(Flat(d) - Flat(a), dir);
        float from = MathF.Max(0, MathF.Min(tc, td)), to = MathF.Min(length, MathF.Max(tc, td));
        return MathF.Max(0, to - from);
    }

    private static float Distance(Vector2 p, Vector2 a, Vector2 dir)
    {
        var ap = p - a;
        return MathF.Abs(dir.X * ap.Y - dir.Y * ap.X);
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);
}
