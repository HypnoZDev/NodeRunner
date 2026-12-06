using System.Numerics;

namespace NodeRunner.Data.NavMeshes;

// Settings of the navmesh made from the collisions (metres).
public sealed record NavMeshGeneratorSettings
{
    public float Cell { get; init; } = 0.5f;
    public float Headroom { get; init; } = 1.8f;
    public float Step { get; init; } = 0.35f;
    public float MinUpNormal { get; init; } = 0.7f;   // Steeper surfaces are walls (about 45°).
    public float WallClearance { get; init; } = 0.3f;
    public float Flatness { get; init; } = 0.2f;      // Furthest a cell may lie from its polygon's plane.
    public float MaxSize { get; init; } = 10f;
    public float Below { get; init; } = 3f;           // How far under / over a replaced polygon new ground is looked for.
    public float Above { get; init; } = 4f;
}

// A navmesh polygon made from the collisions: its corners (seen from above, anticlockwise) and the replaced polygon
// (of the region) it lies in.
public readonly record struct GeneratedPolygon(IReadOnlyList<Vector3> Corners, int Region);

// Makes navmesh polygons from collision triangles inside a region (convex polygons, those being replaced): the ground is
// sampled on a grid, cells where a ped stands (gentle slope, headroom, no wall too close) are joined into flat
// rectangles, cut along the region.
public static class NavMeshGenerator
{
    private const float BucketSize = 2f;

    // groups: per polygon of the region, polygons of the same group may be joined into one (same tile and options);
    // null = each its own.
    public static List<GeneratedPolygon> Generate(IReadOnlyList<Vector3> triangles, IReadOnlyList<IReadOnlyList<Vector3>> region,
        NavMeshGeneratorSettings? settings = null, CancellationToken cancel = default, IReadOnlyList<int>? groups = null)
    {
        settings ??= new NavMeshGeneratorSettings();
        var result = new List<GeneratedPolygon>();
        if (region.Count == 0 || triangles.Count < 3)
            return result;
        var lo = region.SelectMany(r => r).Aggregate(Vector3.Min);
        var hi = region.SelectMany(r => r).Aggregate(Vector3.Max);
        var world = new Triangles(triangles, settings.MinUpNormal);
        float cell = settings.Cell;
        int nx = Math.Max(1, (int)MathF.Ceiling((hi.X - lo.X) / cell)), ny = Math.Max(1, (int)MathF.Ceiling((hi.Y - lo.Y) / cell));
        var regionLow = region.Select(r => r.Min(v => v.Z) - settings.Below).ToArray();
        var regionHigh = region.Select(r => r.Max(v => v.Z) + settings.Above).ToArray();

        // The floors a ped can stand on in each cell (several when floors are stacked).
        var floors = new List<float>[nx, ny];
        for (int x = 0; x < nx; x++)
        {
            cancel.ThrowIfCancellationRequested();
            for (int y = 0; y < ny; y++)
            {
                var min = new Vector3(lo.X + x * cell, lo.Y + y * cell, 0);
                var max = min + new Vector3(cell, cell, 0);
                var under = new List<int>();
                for (int r = 0; r < region.Count; r++)
                {
                    if (NavMeshGeometry.Overlaps(region[r], min, max))
                        under.Add(r);
                }
                floors[x, y] = [];
                if (under.Count == 0)
                    continue;
                var centre = new Vector2(min.X + cell / 2, min.Y + cell / 2);
                foreach (float h in world.Floors(centre, settings))
                {
                    if (under.Any(r => h >= regionLow[r] && h <= regionHigh[r]) && !world.WallNear(new Vector3(centre, h), settings))
                        floors[x, y].Add(h);
                }
            }
        }

        // Rectangles of connected cells close to one plane.
        var taken = new HashSet<(int, int, float)>();
        float? Next(int x, int y, float from, Vector2 fromCentre)
        {
            if (x < 0 || y < 0 || x >= nx || y >= ny)
                return null;
            foreach (float h in floors[x, y])
            {
                if (MathF.Abs(h - from) <= settings.Step && !taken.Contains((x, y, h))
                    && !world.WallBetween(new Vector3(fromCentre, MathF.Max(h, from)), new Vector3(Centre(x, y), MathF.Max(h, from)), settings))
                    return h;
            }
            return null;
        }
        Vector2 Centre(int x, int y) => new(lo.X + (x + 0.5f) * cell, lo.Y + (y + 0.5f) * cell);
        int maxCells = Math.Max(1, (int)(settings.MaxSize / cell));

        for (int y = 0; y < ny; y++)
        {
            cancel.ThrowIfCancellationRequested();
            for (int x = 0; x < nx; x++)
            {
                foreach (float h0 in floors[x, y])
                {
                    if (taken.Contains((x, y, h0)))
                        continue;
                    var rect = new List<(int X, int Y, float H)> { (x, y, h0) };
                    taken.Add((x, y, h0));
                    // Along X.
                    int width = 1;
                    while (width < maxCells && Next(x + width, y, rect[^1].H, Centre(x + width - 1, y)) is { } h)
                    {
                        var added = (x + width, y, h);
                        if (!Flat(rect.Append(added), settings, lo, cell))
                            break;
                        rect.Add(added);
                        taken.Add(added);
                        width++;
                    }
                    // Then whole rows along Y.
                    int height = 1;
                    while (height < maxCells)
                    {
                        var row = new List<(int X, int Y, float H)>();
                        for (int i = 0; i < width; i++)
                        {
                            var below = rect.First(c => c.X == x + i && c.Y == y + height - 1);
                            if (Next(x + i, y + height, below.H, Centre(x + i, y + height - 1)) is not { } h)
                                break;
                            if (i > 0 && (MathF.Abs(h - row[^1].H) > settings.Step
                                || world.WallBetween(new Vector3(Centre(x + i - 1, y + height), h), new Vector3(Centre(x + i, y + height), h), settings)))
                                break;
                            row.Add((x + i, y + height, h));
                        }
                        if (row.Count < width || !Flat(rect.Concat(row), settings, lo, cell))
                            break;
                        foreach (var c in row)
                            taken.Add(c);
                        rect.AddRange(row);
                        height++;
                    }
                    AddPieces(result, rect, x, y, width, height, lo, cell, region, regionLow, regionHigh);
                }
            }
        }
        return Merge(result, groups ?? Enumerable.Range(0, region.Count).ToArray(), settings, cancel);
    }

    private const int MaxCorners = 15;

    // Neighbours of one group sharing a whole side become one polygon while it stays convex and flat.
    public static List<GeneratedPolygon> Merge(List<GeneratedPolygon> polygons, IReadOnlyList<int> groups, NavMeshGeneratorSettings settings,
        CancellationToken cancel = default)
    {
        var list = polygons.Select(p => (Corners: p.Corners.ToList(), p.Region)).ToList();
        var alive = Enumerable.Repeat(true, list.Count).ToList();
        static (int, int, int) Key(Vector3 v) => ((int)MathF.Round(v.X * 50), (int)MathF.Round(v.Y * 50), (int)MathF.Round(v.Z * 10));
        bool changed = true;
        while (changed)
        {
            cancel.ThrowIfCancellationRequested();
            changed = false;
            // Each side by its two ends (start, end).
            var sides = new Dictionary<((int, int, int), (int, int, int)), (int Polygon, int Corner)>();
            for (int p = 0; p < list.Count; p++)
            {
                if (!alive[p])
                    continue;
                var c = list[p].Corners;
                for (int k = 0; k < c.Count; k++)
                    sides.TryAdd((Key(c[k]), Key(c[(k + 1) % c.Count])), (p, k));
            }
            for (int p = 0; p < list.Count; p++)
            {
                if (!alive[p])
                    continue;
                var c = list[p].Corners;
                for (int k = 0; k < c.Count; k++)
                {
                    if (!sides.TryGetValue((Key(c[(k + 1) % c.Count]), Key(c[k])), out var other) || other.Polygon == p || !alive[other.Polygon]
                        || groups[list[other.Polygon].Region] != groups[list[p].Region])
                        continue;
                    var joined = Joined(c, k, list[other.Polygon].Corners, other.Corner);
                    if (joined.Count > MaxCorners || !Convex(joined) || !FlatEnough(joined, settings.Flatness / 2))
                        continue;
                    list[p] = (joined, list[p].Region);
                    alive[other.Polygon] = false;
                    changed = true;
                    break;
                }
                if (changed)
                    break;
            }
        }
        return list.Where((_, i) => alive[i]).Select(p => new GeneratedPolygon(p.Corners, p.Region)).ToList();
    }

    // P and Q glued along P's side k (P[k] -> P[k+1]) which is Q's side j backwards; corners in a line left out.
    private static List<Vector3> Joined(List<Vector3> p, int k, List<Vector3> q, int j)
    {
        var result = new List<Vector3>();
        for (int i = 1; i <= p.Count; i++)
            result.Add(p[(k + i) % p.Count]);        // From P[k+1] round to P[k].
        for (int i = 2; i < q.Count; i++)
            result.Add(q[(j + i) % q.Count]);        // Q after P[k] = Q[j+1], up to before Q[j] = P[k+1].
        var cleaned = new List<Vector3>();
        for (int i = 0; i < result.Count; i++)
        {
            var a = result[(i + result.Count - 1) % result.Count];
            var b = result[i];
            var c = result[(i + 1) % result.Count];
            float cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (MathF.Abs(cross) > 1e-4f * MathF.Max(1f, Vector2.Distance(new(a.X, a.Y), new(c.X, c.Y))))
                cleaned.Add(b);
        }
        return cleaned;
    }

    private static bool Convex(List<Vector3> p)
    {
        if (p.Count < 3)
            return false;
        for (int i = 0; i < p.Count; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Count];
            var c = p[(i + 2) % p.Count];
            if ((b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) < -1e-4f)
                return false;
        }
        return true;
    }

    private static bool FlatEnough(List<Vector3> corners, float within)
    {
        // Plane through the first corner and the two corners furthest from it.
        var a = corners[0];
        var normal = Vector3.Zero;
        for (int i = 1; i + 1 < corners.Count; i++)
            normal += Vector3.Cross(corners[i] - a, corners[i + 1] - a);
        if (normal.Z <= 1e-6f)
            return false;
        normal = Vector3.Normalize(normal);
        return corners.All(v => MathF.Abs(Vector3.Dot(v - a, normal)) / normal.Z <= within);
    }

    // The rectangle cut along each replaced polygon it covers; corners on the plane of its cells.
    private static void AddPieces(List<GeneratedPolygon> result, List<(int X, int Y, float H)> cells, int x, int y, int width, int height,
        Vector3 lo, float cell, IReadOnlyList<IReadOnlyList<Vector3>> region, float[] regionLow, float[] regionHigh)
    {
        var (a, b, c) = Plane(cells, lo, cell);
        float x0 = lo.X + x * cell, y0 = lo.Y + y * cell, x1 = x0 + width * cell, y1 = y0 + height * cell;
        var rectangle = new List<Vector2> { new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1) };
        float mean = cells.Average(k => k.H);
        for (int r = 0; r < region.Count; r++)
        {
            if (mean < regionLow[r] || mean > regionHigh[r])
                continue;
            var piece = Clip(rectangle, region[r]);
            if (piece.Count < 3 || MathF.Abs(Area(piece)) < 0.02f)
                continue;
            result.Add(new GeneratedPolygon(piece.Select(p => new Vector3(p, a + b * p.X + c * p.Y)).ToList(), r));
        }
    }

    // Least squares plane z = a + b x + c y through the cell centres (b, c taken from x, y relative to lo for precision).
    private static (float A, float B, float C) Plane(IEnumerable<(int X, int Y, float H)> cells, Vector3 lo, float cell)
    {
        double n = 0, sx = 0, sy = 0, sz = 0, sxx = 0, syy = 0, sxy = 0, sxz = 0, syz = 0;
        foreach (var (cx, cy, h) in cells)
        {
            double px = (cx + 0.5) * cell, py = (cy + 0.5) * cell;
            n++; sx += px; sy += py; sz += h; sxx += px * px; syy += py * py; sxy += px * py; sxz += px * h; syz += py * h;
        }
        // Solve [n sx sy; sx sxx sxy; sy sxy syy] [a b c] = [sz sxz syz]; degenerate directions keep a flat plane.
        double mx = sx / n, my = sy / n, mz = sz / n;
        double cxx = sxx / n - mx * mx, cyy = syy / n - my * my, cxy = sxy / n - mx * my;
        double cxz = sxz / n - mx * mz, cyz = syz / n - my * mz;
        double det = cxx * cyy - cxy * cxy;
        double b, c;
        if (det > 1e-9)
        {
            b = (cxz * cyy - cyz * cxy) / det;
            c = (cyz * cxx - cxz * cxy) / det;
        }
        else
        {
            b = cxx > 1e-9 ? cxz / cxx : 0;
            c = cyy > 1e-9 ? cyz / cyy : 0;
        }
        double a = mz - b * mx - c * my;
        // Back to world x, y.
        return ((float)(a - b * lo.X - c * lo.Y), (float)b, (float)c);
    }

    private static bool Flat(IEnumerable<(int X, int Y, float H)> cells, NavMeshGeneratorSettings settings, Vector3 lo, float cell)
    {
        var list = cells.ToList();
        var (a, b, c) = Plane(list, lo, cell);
        foreach (var (x, y, h) in list)
        {
            float px = lo.X + (x + 0.5f) * cell, py = lo.Y + (y + 0.5f) * cell;
            if (MathF.Abs(a + b * px + c * py - h) > settings.Flatness)
                return false;
        }
        return true;
    }

    // The part of a polygon inside a convex anticlockwise polygon (seen from above).
    public static List<Vector2> Clip(List<Vector2> polygon, IReadOnlyList<Vector3> convex)
    {
        var output = polygon;
        float sign = MathF.Sign(Area(convex.Select(v => new Vector2(v.X, v.Y)).ToList()));
        if (sign == 0)
            return [];
        for (int i = 0; i < convex.Count && output.Count > 0; i++)
        {
            var a = new Vector2(convex[i].X, convex[i].Y);
            var b = new Vector2(convex[(i + 1) % convex.Count].X, convex[(i + 1) % convex.Count].Y);
            if (Vector2.DistanceSquared(a, b) < 1e-8f)
                continue;
            float Side(Vector2 p) => sign * ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X));
            var input = output;
            output = [];
            for (int k = 0; k < input.Count; k++)
            {
                var p = input[k];
                var q = input[(k + 1) % input.Count];
                float sp = Side(p), sq = Side(q);
                if (sp >= 0)
                    output.Add(p);
                if ((sp >= 0) != (sq >= 0))
                    output.Add(p + (q - p) * (sp / (sp - sq)));
            }
        }
        // Corners closer than 1 cm are one.
        var cleaned = new List<Vector2>();
        foreach (var p in output)
        {
            if (cleaned.Count == 0 || Vector2.Distance(cleaned[^1], p) > 0.01f)
                cleaned.Add(p);
        }
        if (cleaned.Count > 1 && Vector2.Distance(cleaned[0], cleaned[^1]) <= 0.01f)
            cleaned.RemoveAt(cleaned.Count - 1);
        return cleaned;
    }

    private static float Area(List<Vector2> polygon)
    {
        float sum = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum / 2;
    }

    // The collision triangles sorted into square buckets.
    private sealed class Triangles
    {
        private readonly IReadOnlyList<Vector3> _corners;
        private readonly Dictionary<(int, int), List<int>> _buckets = [];
        private readonly bool[] _floor;

        public Triangles(IReadOnlyList<Vector3> corners, float minUpNormal)
        {
            _corners = corners;
            int count = corners.Count / 3;
            _floor = new bool[count];
            for (int t = 0; t < count; t++)
            {
                var a = corners[t * 3];
                var b = corners[t * 3 + 1];
                var c = corners[t * 3 + 2];
                var normal = Vector3.Cross(b - a, c - a);
                float length = normal.Length();
                if (length < 1e-6f)
                    continue;
                _floor[t] = MathF.Abs(normal.Z) / length >= minUpNormal;
                var min = Vector3.Min(a, Vector3.Min(b, c));
                var max = Vector3.Max(a, Vector3.Max(b, c));
                int x0 = Bucket(min.X), x1 = Bucket(max.X), y0 = Bucket(min.Y), y1 = Bucket(max.Y);
                if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > 4096)
                    continue; // A huge triangle (sea floor...): far bigger than any region.
                for (int x = x0; x <= x1; x++)
                {
                    for (int y = y0; y <= y1; y++)
                    {
                        if (!_buckets.TryGetValue((x, y), out var list))
                            _buckets[(x, y)] = list = [];
                        list.Add(t);
                    }
                }
            }
        }

        private static int Bucket(float v) => (int)MathF.Floor(v / BucketSize);

        private IEnumerable<int> Near(float minX, float minY, float maxX, float maxY)
        {
            var seen = new HashSet<int>();
            for (int x = Bucket(minX); x <= Bucket(maxX); x++)
            {
                for (int y = Bucket(minY); y <= Bucket(maxY); y++)
                {
                    if (!_buckets.TryGetValue((x, y), out var list))
                        continue;
                    foreach (int t in list)
                    {
                        if (seen.Add(t))
                            yield return t;
                    }
                }
            }
        }

        // Heights of the floors at a point with headroom above them, lowest first.
        public List<float> Floors(Vector2 at, NavMeshGeneratorSettings settings)
        {
            var hits = new List<(float Z, bool Floor)>();
            foreach (int t in Near(at.X, at.Y, at.X, at.Y))
            {
                if (HeightAt(t, at) is { } z)
                    hits.Add((z, _floor[t]));
            }
            hits.Sort((p, q) => p.Z.CompareTo(q.Z));
            var floors = new List<float>();
            for (int i = 0; i < hits.Count; i++)
            {
                if (!hits[i].Floor)
                    continue;
                float z = hits[i].Z;
                // The surface just above, other than this one again (two-sided or doubled triangles).
                float? above = null;
                for (int j = i + 1; j < hits.Count; j++)
                {
                    if (hits[j].Z > z + 0.05f)
                    {
                        above = hits[j].Z;
                        break;
                    }
                }
                if ((above is null || above.Value - z >= settings.Headroom) && (floors.Count == 0 || z - floors[^1] > 0.05f))
                    floors.Add(z);
            }
            return floors;
        }

        private float? HeightAt(int t, Vector2 p)
        {
            var a = _corners[t * 3];
            var b = _corners[t * 3 + 1];
            var c = _corners[t * 3 + 2];
            float d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
            if (MathF.Abs(d) < 1e-9f)
                return null;
            float u = ((b.Y - c.Y) * (p.X - c.X) + (c.X - b.X) * (p.Y - c.Y)) / d;
            float v = ((c.Y - a.Y) * (p.X - c.X) + (a.X - c.X) * (p.Y - c.Y)) / d;
            float w = 1 - u - v;
            const float E = -1e-4f;
            if (u < E || v < E || w < E)
                return null;
            return u * a.Z + v * b.Z + w * c.Z;
        }

        // A wall this close to a ped standing there (knee and chest height).
        public bool WallNear(Vector3 feet, NavMeshGeneratorSettings settings)
        {
            float r = settings.WallClearance;
            foreach (var d in (ReadOnlySpan<Vector2>)[new(r, 0), new(-r, 0), new(0, r), new(0, -r), new(r * 0.7f, r * 0.7f), new(-r * 0.7f, r * 0.7f),
                new(r * 0.7f, -r * 0.7f), new(-r * 0.7f, -r * 0.7f)])
            {
                if (WallBetween(feet, feet + new Vector3(d, 0), settings))
                    return true;
            }
            return false;
        }

        public bool WallBetween(Vector3 from, Vector3 to, NavMeshGeneratorSettings settings)
        {
            foreach (float lift in (ReadOnlySpan<float>)[settings.Step + 0.1f, 1.0f, settings.Headroom - 0.2f])
            {
                var p = from + new Vector3(0, 0, lift);
                var q = to + new Vector3(0, 0, lift);
                foreach (int t in Near(MathF.Min(p.X, q.X), MathF.Min(p.Y, q.Y), MathF.Max(p.X, q.X), MathF.Max(p.Y, q.Y)))
                {
                    if (Crosses(t, p, q))
                        return true;
                }
            }
            return false;
        }

        // Möller-Trumbore, the segment p-q only.
        private bool Crosses(int t, Vector3 p, Vector3 q)
        {
            var a = _corners[t * 3];
            var e1 = _corners[t * 3 + 1] - a;
            var e2 = _corners[t * 3 + 2] - a;
            var dir = q - p;
            var h = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, h);
            if (MathF.Abs(det) < 1e-9f)
                return false;
            float inv = 1f / det;
            var s = p - a;
            float u = inv * Vector3.Dot(s, h);
            if (u < 0 || u > 1)
                return false;
            var qv = Vector3.Cross(s, e1);
            float v = inv * Vector3.Dot(dir, qv);
            if (v < 0 || u + v > 1)
                return false;
            float k = inv * Vector3.Dot(e2, qv);
            return k >= 0 && k <= 1;
        }
    }
}
