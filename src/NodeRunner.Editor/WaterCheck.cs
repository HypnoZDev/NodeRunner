using System.Numerics;
using NodeRunner.Data.Water;

namespace NodeRunner.Editor;

// Checks of the project's water before a FiveM export: changed or added surfaces far above the ground or under it,
// surfaces overlapping another one at another height (the game's files have none), other resources shipping a water file.
public static class WaterCheck
{
    public enum Problem { Floating, Buried, Overlap }

    public sealed record Issue(Problem Problem, WaterRef Item, WaterArea Area, WaterArea? Other = null);

    // Surfaces above the sea level only (the sea's floor is far below on purpose).
    private const float SeaLevel = 1f;

    // Lakes and rivers of the game are rarely deeper than this.
    public const float MaxDepth = 25f;

    // Surfaces looked at, at most (each one reads the collisions under it).
    private const int MaxChecked = 60;

    private const float MinOverlap = 4f; // Square metres.

    // all: every item shown (the game's with the project's changes, and the added ones); touched: changed or added.
    // ground: height of the collision below a point (rays from just above it), null when nothing lies below or the
    // collisions are not known (then no height check).
    public static List<Issue> Check(IReadOnlyList<(WaterRef Ref, WaterArea Area)> all, Func<WaterRef, bool> touched,
        Func<Vector3, float?>? ground)
    {
        var issues = new List<Issue>();
        var surfaces = all.Where(a => a.Area.Kind == WaterKind.Surface && !a.Area.Invisible).ToList();
        var checkedSurfaces = surfaces.Where(s => touched(s.Ref)).Take(MaxChecked).ToList();
        var told = new HashSet<(WaterRef, WaterRef)>();
        foreach (var (item, area) in checkedSurfaces)
        {
            if (ground is not null && area.Z > SeaLevel)
            {
                var samples = Samples(area).ToList();
                // Far above the ground everywhere (or nothing at all below).
                if (samples.All(p => ground(new Vector3(p, area.Z)) is not { } g || g < area.Z - MaxDepth))
                    issues.Add(new Issue(Problem.Floating, item, area));
                // Ground above the water everywhere: hidden.
                else if (samples.All(p => ground(new Vector3(p, area.Z + 30f)) is { } g && g > area.Z + 0.5f))
                    issues.Add(new Issue(Problem.Buried, item, area));
            }
            foreach (var (other, otherArea) in surfaces)
            {
                if (other == item || MathF.Abs(otherArea.Z - area.Z) <= 0.25f || OverlapArea(area, otherArea) < MinOverlap)
                    continue;
                // A pair of touched surfaces is told once.
                if (!told.Add((other, item)) || !told.Add((item, other)))
                    continue;
                issues.Add(new Issue(Problem.Overlap, item, area, otherArea));
                break;
            }
        }
        return issues;
    }

    // The middle and four points halfway to the corners (inside the triangle of a cut surface).
    private static IEnumerable<Vector2> Samples(WaterArea area)
    {
        var center = area.Center;
        yield return center;
        foreach (var corner in new[] { area.Min, area.Max, new Vector2(area.MinX, area.MaxY), new Vector2(area.MaxX, area.MinY) })
        {
            var p = Vector2.Lerp(center, corner, 0.5f);
            if (area.Contains(p.X, p.Y))
                yield return p;
        }
    }

    private static float OverlapArea(WaterArea a, WaterArea b)
    {
        float w = MathF.Min(a.MaxX, b.MaxX) - MathF.Max(a.MinX, b.MinX);
        float h = MathF.Min(a.MaxY, b.MaxY) - MathF.Max(a.MinY, b.MinY);
        return w > 0f && h > 0f ? w * h : 0f;
    }

    // Water files of other resources under root (a server's "resources" folder): only one water is loaded at a time.
    public static List<string> OtherWaterFiles(string root, IReadOnlyCollection<string> ownResourceFolders)
    {
        var found = new List<string>();
        if (!Directory.Exists(root))
            return found;
        var own = ownResourceFolders.Select(f => Path.GetFullPath(f).TrimEnd('\\', '/') + Path.DirectorySeparatorChar).ToList();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "water*.xml", options))
            {
                if (!own.Any(o => file.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
                    found.Add(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return found;
    }
}
