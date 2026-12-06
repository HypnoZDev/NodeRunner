using System.Numerics;

namespace NodeRunner.Data.NavMeshes;

// Moving vertices of a navmesh tile: what the game reads from their places (box and centre of each polygon, polygons
// listed by the squares of the sector tree) is worked out again for the polygons that use them.
public static class NavMeshGeometry
{
    // A vertex this close to the tile's side lies on it: the tile next to it has the same vertex there.
    public const float BorderTolerance = 0.01f;

    // Where a vertex taken from `from` may go: inside its tile, and still on the side of the tile it lies on.
    public static Vector3 Constrain(Vector3 from, Vector3 to, Vector3 tileMin, Vector3 tileMax)
    {
        float x = OnSide(from.X, tileMin.X, tileMax.X) ? from.X : Math.Clamp(to.X, tileMin.X, tileMax.X);
        float y = OnSide(from.Y, tileMin.Y, tileMax.Y) ? from.Y : Math.Clamp(to.Y, tileMin.Y, tileMax.Y);
        return new Vector3(x, y, to.Z);
    }

    public static bool OnSide(float value, float min, float max) =>
        MathF.Abs(value - min) < BorderTolerance || MathF.Abs(value - max) < BorderTolerance;

    // The file with vertices at new places (world positions). The tile's box grows upwards or downwards if needed.
    // alsoDone: polygons whose box, centre and place in the sector tree are worked out even if none of their corners moved.
    public static NavMeshFile MoveVertices(NavMeshFile file, IReadOnlyDictionary<int, Vector3> moves, IReadOnlyCollection<int>? alsoDone = null)
    {
        var moved = moves.Where(m => m.Key >= 0 && m.Key < file.Vertices.Count).ToDictionary(m => m.Key, m => m.Value);
        alsoDone ??= [];
        if (moved.Count == 0 && alsoDone.Count == 0)
            return file;
        var oldMin = file.Min;
        var oldMax = file.Min + file.Size;
        var positions = file.Vertices.Select(file.PositionOf).ToList();
        foreach (var (index, to) in moved)
            positions[index] = new Vector3(Math.Clamp(to.X, oldMin.X, oldMax.X), Math.Clamp(to.Y, oldMin.Y, oldMax.Y), to.Z);

        float low = MathF.Min(oldMin.Z, moved.Keys.Select(i => positions[i].Z).DefaultIfEmpty(oldMin.Z).Min());
        float high = MathF.Max(oldMax.Z, moved.Keys.Select(i => positions[i].Z).DefaultIfEmpty(oldMax.Z).Max());
        bool grown = low < oldMin.Z || high > oldMax.Z;
        var min = oldMin with { Z = low };
        var size = file.Size with { Z = high - low };

        var vertices = file.Vertices.ToList();
        foreach (int i in grown ? Enumerable.Range(0, vertices.Count) : moved.Keys)
            vertices[i] = Quantize(positions[i], min, size);

        var tree = Clone(file.SectorTree);
        var portals = file.Portals;
        if (grown)
        {
            tree.Min = tree.Min with { Z = low };
            tree.Max = tree.Max with { Z = high };
            foreach (var sector in AllSectors(tree))
            {
                if (sector.Data is not { } data)
                    continue;
                for (int i = 0; i < data.Points.Count; i++)
                {
                    var p = data.Points[i];
                    var at = Quantize(Dequantize(new NavMeshFile.Vertex(p.X, p.Y, p.Z), oldMin, file.Size), min, size);
                    data.Points[i] = p with { X = at.X, Y = at.Y, Z = at.Z };
                }
            }
            portals = file.Portals.Select(p => p with
            {
                From = Quantize(Dequantize(p.From, oldMin, file.Size), min, size),
                To = Quantize(Dequantize(p.To, oldMin, file.Size), min, size),
            }).ToList();
        }

        var polygons = file.Polygons.ToList();
        var touched = new HashSet<int>();
        var corners = new Dictionary<int, List<Vector3>>();
        for (int p = 0; p < polygons.Count; p++)
        {
            var polygon = polygons[p];
            if (polygon.FirstIndex < 0 || polygon.FirstIndex + polygon.IndexCount > file.Indices.Count || polygon.IndexCount == 0)
                continue;
            bool uses = alsoDone.Contains(p);
            for (int k = 0; k < polygon.IndexCount && !uses; k++)
                uses = moved.ContainsKey(file.Indices[polygon.FirstIndex + k]);
            if (!uses)
                continue;
            var shown = Enumerable.Range(polygon.FirstIndex, polygon.IndexCount)
                .Select(k => Dequantize(vertices[file.Indices[k]], min, size)).ToList();
            var cell = CellOf(shown);
            polygons[p] = polygon with { Cell = cell, Flags2 = (polygon.Flags2 & 0xFFFF0000u) | CentreOf(shown, cell) };
            touched.Add(p);
            corners[p] = shown;
        }

        foreach (var sector in AllSectors(tree))
        {
            if (sector.Data is not { } data || touched.Count == 0)
                continue;
            var ids = data.PolygonIds.Where(id => !touched.Contains(id)).Select(id => (int)id).ToList();
            foreach (int p in touched)
            {
                if (Overlaps(corners[p], sector.Min, sector.Max))
                    ids.Add(p);
            }
            ids.Sort();
            data.PolygonIds.Clear();
            data.PolygonIds.AddRange(ids.Select(id => (ushort)id));
        }

        return new NavMeshFile
        {
            TypeTag = file.TypeTag,
            ContentFlags = file.ContentFlags,
            NameHash = file.NameHash,
            AreaId = file.AreaId,
            Size = size,
            Vertices = vertices,
            Indices = file.Indices,
            Edges = file.Edges,
            AdjacentAreas = file.AdjacentAreas,
            Polygons = polygons,
            SectorTree = tree,
            Portals = portals,
            PortalLinks = file.PortalLinks,
        };
    }

    public static NavMeshFile.Vertex Quantize(Vector3 position, Vector3 min, Vector3 size) => new(
        Fraction(position.X, min.X, size.X), Fraction(position.Y, min.Y, size.Y), Fraction(position.Z, min.Z, size.Z));

    private static ushort Fraction(float value, float min, float size) =>
        size <= 0 ? (ushort)0 : (ushort)Math.Clamp(MathF.Round((value - min) / size * ushort.MaxValue), 0, ushort.MaxValue);

    private static Vector3 Dequantize(NavMeshFile.Vertex v, Vector3 min, Vector3 size) =>
        min + new Vector3(v.X, v.Y, v.Z) / ushort.MaxValue * size;

    // The polygon's box in quarter metres, around all its corners (give or take 1 cm, the vertices being rounded).
    public static NavMeshFile.Box CellOf(IReadOnlyList<Vector3> corners)
    {
        var slack = new Vector3(0.04f);
        var lo = corners.Aggregate(Vector3.Min) * 4f + slack;
        var hi = corners.Aggregate(Vector3.Max) * 4f - slack;
        return new NavMeshFile.Box(Quarter(MathF.Floor(lo.X)), Quarter(MathF.Ceiling(hi.X)), Quarter(MathF.Floor(lo.Y)),
            Quarter(MathF.Ceiling(hi.Y)), Quarter(MathF.Floor(lo.Z)), Quarter(MathF.Ceiling(hi.Z)));
    }

    private static short Quarter(float value) => (short)Math.Clamp(value, short.MinValue, short.MaxValue);

    // The average of the corners, as fractions (0..255) of the box across X then Y: the two low bytes of Flags2.
    public static uint CentreOf(IReadOnlyList<Vector3> corners, NavMeshFile.Box cell)
    {
        var centre = corners.Aggregate(Vector3.Zero, (a, b) => a + b) / corners.Count;
        return Byte(centre.X, cell.MinX, cell.MaxX) | (Byte(centre.Y, cell.MinY, cell.MaxY) << 8);
    }

    private static uint Byte(float value, short min, short max)
    {
        float span = (max - min) / 4f;
        return span <= 0 ? 0u : (uint)Math.Clamp((int)((value - min / 4f) / span * 255f), 0, 255);
    }

    // Whether a polygon (seen from above) touches a square of the sector tree, borders included.
    public static bool Overlaps(IReadOnlyList<Vector3> polygon, Vector3 min, Vector3 max)
    {
        if (polygon.Max(v => v.X) < min.X || polygon.Min(v => v.X) > max.X || polygon.Max(v => v.Y) < min.Y || polygon.Min(v => v.Y) > max.Y)
            return false;
        Span<Vector2> square = [new(min.X, min.Y), new(max.X, min.Y), new(max.X, max.Y), new(min.X, max.Y)];
        for (int i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            var normal = new Vector2(a.Y - b.Y, b.X - a.X);
            if (normal.LengthSquared() < 1e-12f)
                continue;
            float pMin = float.MaxValue, pMax = float.MinValue, sMin = float.MaxValue, sMax = float.MinValue;
            foreach (var v in polygon)
            {
                float d = Vector2.Dot(normal, new Vector2(v.X, v.Y));
                pMin = MathF.Min(pMin, d);
                pMax = MathF.Max(pMax, d);
            }
            foreach (var v in square)
            {
                float d = Vector2.Dot(normal, v);
                sMin = MathF.Min(sMin, d);
                sMax = MathF.Max(sMax, d);
            }
            if (pMax < sMin || sMax < pMin)
                return false;
        }
        return true;
    }

    private static NavMeshFile.Sector Clone(NavMeshFile.Sector sector) => new()
    {
        Min = sector.Min,
        Max = sector.Max,
        Cell = sector.Cell,
        Data = sector.Data is { } data
            ? new NavMeshFile.SectorData { FirstPoint = data.FirstPoint, PolygonIds = [.. data.PolygonIds], Points = [.. data.Points] }
            : null,
        Children = sector.Children.Select(Clone).ToList(),
    };

    private static IEnumerable<NavMeshFile.Sector> AllSectors(NavMeshFile.Sector root)
    {
        var stack = new Stack<NavMeshFile.Sector>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var sector = stack.Pop();
            yield return sector;
            foreach (var child in sector.Children)
                stack.Push(child);
        }
    }
}
