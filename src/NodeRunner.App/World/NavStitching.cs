using System.Numerics;
using NodeRunner.Data.NavMeshes;

namespace NodeRunner.App.World;

// How polygons made from the collisions join each other and the navmesh around them: sides split where a neighbour's
// side starts or ends, each piece of side linked to the polygon along it. Only polygons reached from the navmesh around
// are kept (a closed hollow building has a floor inside its collision, but no way in).
internal static class NavStitching
{
    public const int MaxCorners = 15;
    private const float CellSize = 2f;
    private const float MinOverlap = 0.05f;

    public sealed record Result(
        List<List<Vector3>> Polygons,
        List<int> Kept,
        List<(int From, int Corner, int To)> Inside,
        List<(int From, int Corner, NavMeshEdgeRef Side)> ToAround,
        List<(NavMeshEdgeRef Side, int To)> FromAround);

    public static Result Plan(IReadOnlyList<GeneratedPolygon> pieces, IReadOnlyList<(NavMeshEdgeRef Side, Vector3 A, Vector3 B)> around)
    {
        var points = pieces.SelectMany(p => p.Corners).Concat(around.SelectMany(s => new[] { s.A, s.B })).ToList();
        var grid = new Dictionary<(int, int), List<Vector3>>();
        foreach (var p in points)
            Add(grid, Cell(p.X), Cell(p.Y), p);
        var polygons = new List<List<Vector3>>();
        foreach (var piece in pieces)
        {
            var lo = piece.Corners.Aggregate(Vector3.Min);
            var hi = piece.Corners.Aggregate(Vector3.Max);
            var near = Query(grid, lo, hi).ToList();
            polygons.Add(NavMeshStitch.SplitSides([piece.Corners], near, MaxCorners)[0]);
        }

        // The sides of the new polygons, by the cells they cross.
        var sides = new Dictionary<(int, int), List<(int Polygon, int Corner)>>();
        for (int p = 0; p < polygons.Count; p++)
        {
            for (int k = 0; k < polygons[p].Count; k++)
            {
                var (a, b) = SideOf(polygons, p, k);
                foreach (var cell in Cells(Vector3.Min(a, b), Vector3.Max(a, b)))
                    Add(sides, cell.Item1, cell.Item2, (p, k));
            }
        }

        var inside = new List<(int, int, int)>();
        var toAround = new List<(int, int, NavMeshEdgeRef)>();
        var aroundGrid = new Dictionary<(int, int), List<int>>();
        for (int s = 0; s < around.Count; s++)
        {
            foreach (var cell in Cells(Vector3.Min(around[s].A, around[s].B), Vector3.Max(around[s].A, around[s].B)))
                Add(aroundGrid, cell.Item1, cell.Item2, s);
        }
        for (int p = 0; p < polygons.Count; p++)
        {
            for (int k = 0; k < polygons[p].Count; k++)
            {
                var (a, b) = SideOf(polygons, p, k);
                var lo = Vector3.Min(a, b);
                var hi = Vector3.Max(a, b);
                (int P, float Overlap) best = (-1, MinOverlap);
                foreach (var (q, m) in Distinct(Cells(lo, hi).SelectMany(c => sides.GetValueOrDefault(c) ?? [])))
                {
                    if (q == p)
                        continue;
                    var (c, d) = SideOf(polygons, q, m);
                    float overlap = NavMeshStitch.Overlap(a, b, c, d);
                    if (overlap > best.Overlap)
                        best = (q, overlap);
                }
                if (best.P >= 0)
                {
                    inside.Add((p, k, best.P));
                    continue;
                }
                (int S, float Overlap) outer = (-1, MinOverlap);
                foreach (int s in Distinct(Cells(lo, hi).SelectMany(c => aroundGrid.GetValueOrDefault(c) ?? [])))
                {
                    float overlap = NavMeshStitch.Overlap(a, b, around[s].A, around[s].B);
                    if (overlap > outer.Overlap)
                        outer = (s, overlap);
                }
                if (outer.S >= 0)
                    toAround.Add((p, k, around[outer.S].Side));
            }
        }

        // Kept: the polygons joined, through each other, to the navmesh around (all of them when there is none around).
        var root = Enumerable.Range(0, polygons.Count).ToArray();
        int Find(int i) => root[i] == i ? i : root[i] = Find(root[i]);
        foreach (var (p, _, q) in inside)
            root[Find(p)] = Find(q);
        var reached = toAround.Select(t => Find(t.Item1)).ToHashSet();
        var kept = Enumerable.Range(0, polygons.Count).Where(p => around.Count == 0 || reached.Contains(Find(p))).ToList();
        var keptSet = kept.ToHashSet();

        // Each side around goes to the kept polygon running furthest along it.
        var fromAround = new List<(NavMeshEdgeRef, int)>();
        for (int s = 0; s < around.Count; s++)
        {
            var lo = Vector3.Min(around[s].A, around[s].B);
            var hi = Vector3.Max(around[s].A, around[s].B);
            (int P, float Overlap) best = (-1, MinOverlap);
            foreach (var (p, k) in Distinct(Cells(lo, hi).SelectMany(c => sides.GetValueOrDefault(c) ?? [])))
            {
                if (!keptSet.Contains(p))
                    continue;
                var (a, b) = SideOf(polygons, p, k);
                float overlap = NavMeshStitch.Overlap(around[s].A, around[s].B, a, b);
                if (overlap > best.Overlap)
                    best = (p, overlap);
            }
            if (best.P >= 0)
                fromAround.Add((around[s].Side, best.P));
        }

        return new Result(polygons, kept,
            inside.Where(l => keptSet.Contains(l.Item1) && keptSet.Contains(l.Item3)).ToList(),
            toAround.Where(l => keptSet.Contains(l.Item1)).ToList(),
            fromAround);
    }

    private static (Vector3 A, Vector3 B) SideOf(List<List<Vector3>> polygons, int p, int k) =>
        (polygons[p][k], polygons[p][(k + 1) % polygons[p].Count]);

    private static int Cell(float v) => (int)MathF.Floor(v / CellSize);

    private static IEnumerable<(int, int)> Cells(Vector3 lo, Vector3 hi)
    {
        for (int x = Cell(lo.X - 0.05f); x <= Cell(hi.X + 0.05f); x++)
        {
            for (int y = Cell(lo.Y - 0.05f); y <= Cell(hi.Y + 0.05f); y++)
                yield return (x, y);
        }
    }

    private static IEnumerable<Vector3> Query(Dictionary<(int, int), List<Vector3>> grid, Vector3 lo, Vector3 hi) =>
        Cells(lo, hi).SelectMany(c => grid.GetValueOrDefault(c) ?? []);

    private static IEnumerable<T> Distinct<T>(IEnumerable<T> items) => items.Distinct();

    private static void Add<T>(Dictionary<(int, int), List<T>> grid, int x, int y, T item)
    {
        if (!grid.TryGetValue((x, y), out var list))
            grid[(x, y)] = list = [];
        list.Add(item);
    }
}
