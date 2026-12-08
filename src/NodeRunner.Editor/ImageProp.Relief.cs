using System.Numerics;

namespace NodeRunner.Editor;

// The front of a plaque in relief, in two passes. First square cells cut in four only where the relief is not flat
// across them, down to the finest detail of the relief map: neighbouring cells differ by one cut at most, and a cell
// meets its finer neighbours at their corners, so no crack opens (a round face is the same grid on a square, drawn onto
// the disc). Then its triangles are merged where that changes the shape least (ModelSimplifier): big ones on the flat
// parts, thin ones along the edges of the raised parts, following them instead of making steps.
public static partial class ImageProp
{
    // Side of the biggest cells, in finest cells.
    private const int RootCells = 64;

    // Finest cells across the longer side, tried from the first: fewer when the first pass would be too big to merge
    // quickly.
    private static readonly int[] FinestCells = [512, 384, 256, 192, 128];
    private const int MaxGridPoints = 160_000;

    // How far the first pass may stray from the relief (a part of its height) before a cell is cut.
    private const float Tolerance = 0.05f;

    // Cells of this size or less are checked point by point; bigger ones are cut as soon as the relief varies in them.
    private const int CheckedCells = 16;

    // A round face's rim keeps at least this many points in the first pass.
    private const int RoundOutline = 256;

    // Triangles of the front, at most, once merged; fewer when merging more would change its shape by more than
    // MergeError (a part of the relief's height).
    private const int FaceTriangles = 24_000;
    private const float MergeError = 0.25f;

    // The front in relief, added to mesh; returns its outline, going round. vertex: the vertex of a point of the face
    // (-1 to 1 across it, x to the right and y up); rise: how raised a point of the face is, 0 to 1; relief: how far
    // the raised parts stand out (m).
    private static List<int> ReliefFace(Mesh mesh, Func<Vector2, Vertex> vertex, Func<Vector2, float> rise, bool round, float aspect,
        float relief)
    {
        Grid? grid = null;
        foreach (int finest in FinestCells)
        {
            int roots = finest / RootCells;
            int across = roots, up = roots;
            if (!round && aspect >= 1)
                across = Math.Max(1, (int)MathF.Round(roots / aspect));
            else if (!round)
                up = Math.Max(1, (int)MathF.Round(roots * aspect));
            grid = new Grid(across * RootCells, up * RootCells, round, rise);
            if (grid.Build() <= MaxGridPoints)
                break;
        }
        var dense = new Mesh();
        grid!.Write(dense, p => dense.Add(vertex(p)));

        // Merged as long as the shape hardly changes (error: squared distances to the planes of the triangles merged),
        // then down to FaceTriangles if still above.
        float allowed = MergeError * relief;
        var merged = Merge(dense, 0, allowed * allowed);
        if (merged.Indices.Count / 3 > FaceTriangles)
            merged = Merge(merged, FaceTriangles, double.MaxValue);
        int start = mesh.Vertices.Count;
        mesh.Vertices.AddRange(merged.Vertices);
        mesh.Indices.AddRange(merged.Indices.Select(i => start + i));
        return Outline(mesh, start, [.. merged.Indices]);
    }

    private static Mesh Merge(Mesh mesh, int triangles, double maxError)
    {
        var (kept, indices, positions) = ModelSimplifier.Simplify([.. mesh.Vertices.Select(v => v.Position)], [.. mesh.Indices],
            triangles, maxError);
        var merged = new Mesh();
        foreach (int k in kept)
            merged.Add(mesh.Vertices[k] with { Position = positions[k] });
        merged.Indices.AddRange(indices);
        return merged;
    }

    // The border of a face (its triangles numbered from start): the edges no other triangle has, joined end to end.
    private static List<int> Outline(Mesh mesh, int start, int[] indices)
    {
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < indices.Length; i += 3)
        {
            for (int k = 0; k < 3; k++)
                edges.Add((indices[i + k], indices[i + (k + 1) % 3]));
        }
        var next = new Dictionary<int, int>();
        foreach (var (a, b) in edges)
        {
            if (!edges.Contains((b, a)))
                next[a] = b;
        }
        var outline = new List<int>(next.Count);
        if (next.Count == 0)
            return outline;
        int first = next.Keys.Min(), at = first;
        do
        {
            outline.Add(start + at);
            at = next[at];
        }
        while (at != first && outline.Count <= next.Count);
        return outline;
    }

    // A point of a square (-1 to 1 each way) onto the disc of radius 1: its border onto the circle, its middle lines
    // onto the disc's (Shirley and Chiu's concentric mapping, which stretches little).
    internal static Vector2 Disc(Vector2 square)
    {
        float a = square.X, b = square.Y;
        if (a == 0 && b == 0)
            return Vector2.Zero;
        float r, angle;
        if (MathF.Abs(a) > MathF.Abs(b))
        {
            r = a;
            angle = MathF.PI / 4 * (b / a);
        }
        else
        {
            r = b;
            angle = MathF.PI / 2 - MathF.PI / 4 * (a / b);
        }
        return r * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
    }

    private sealed class Grid
    {
        private readonly int _width, _height;
        private readonly bool _round;
        private readonly float[] _rise;
        // Lowest and highest rise in each aligned block of 2^level cells, level by level.
        private readonly List<(float[] Low, float[] High)> _levels = [];
        // Side of the cell each finest cell belongs to.
        private readonly int[] _size;
        // Points used, by their place on the grid (y * (width + 1) + x), and the triangles between them.
        private readonly HashSet<int> _points = [];
        private readonly List<(int A, int B, int C)> _triangles = [];

        public Grid(int width, int height, bool round, Func<Vector2, float> rise)
        {
            _width = width;
            _height = height;
            _round = round;
            _size = new int[width * height];
            _rise = new float[(width + 1) * (height + 1)];
            Parallel.For(0, height + 1, y =>
            {
                for (int x = 0; x <= width; x++)
                    _rise[y * (width + 1) + x] = Math.Clamp(rise(Face(x, y)), 0f, 1f);
            });
            BuildLevels();
        }

        public Vector2 Face(int x, int y)
        {
            var square = new Vector2(-1 + 2f * x / _width, -1 + 2f * y / _height);
            return _round ? Disc(square) : square;
        }

        private float Rise(int x, int y) => _rise[y * (_width + 1) + x];

        private void BuildLevels()
        {
            int w = _width, h = _height;
            var low = new float[w * h];
            var high = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float a = Rise(x, y), b = Rise(x + 1, y), c = Rise(x, y + 1), d = Rise(x + 1, y + 1);
                    low[y * w + x] = Math.Min(Math.Min(a, b), Math.Min(c, d));
                    high[y * w + x] = Math.Max(Math.Max(a, b), Math.Max(c, d));
                }
            }
            _levels.Add((low, high));
            for (int size = 2; size <= RootCells; size *= 2)
            {
                var (fineLow, fineHigh) = _levels[^1];
                int fw = w;
                w /= 2;
                h /= 2;
                low = new float[w * h];
                high = new float[w * h];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = 2 * y * fw + 2 * x;
                        low[y * w + x] = Math.Min(Math.Min(fineLow[i], fineLow[i + 1]), Math.Min(fineLow[i + fw], fineLow[i + fw + 1]));
                        high[y * w + x] = Math.Max(Math.Max(fineHigh[i], fineHigh[i + 1]), Math.Max(fineHigh[i + fw], fineHigh[i + fw + 1]));
                    }
                }
                _levels.Add((low, high));
            }
        }

        // Cuts the cells, then triangulates them; returns how many points the face has.
        public int Build()
        {
            for (int y = 0; y < _height; y += RootCells)
            {
                for (int x = 0; x < _width; x += RootCells)
                    Cut(x, y, RootCells);
            }
            Balance();
            Triangulate();
            return _points.Count;
        }

        private void Cut(int x, int y, int size)
        {
            if (size > 1 && MustCut(x, y, size))
            {
                int half = size / 2;
                Cut(x, y, half);
                Cut(x + half, y, half);
                Cut(x, y + half, half);
                Cut(x + half, y + half, half);
                return;
            }
            Fill(x, y, size);
        }

        private void Fill(int x, int y, int size)
        {
            for (int j = y; j < y + size; j++)
                Array.Fill(_size, size, j * _width + x, size);
        }

        private bool MustCut(int x, int y, int size)
        {
            // A round rim made of enough points.
            if (_round && size * RoundOutline > 4 * _width && (x == 0 || y == 0 || x + size == _width || y + size == _height))
                return true;
            int level = System.Numerics.BitOperations.Log2((uint)size);
            var (low, high) = _levels[level];
            int i = (y / size) * (_width / size) + x / size;
            if (high[i] - low[i] <= Tolerance)
                return false;
            if (size > CheckedCells)
                return true;
            // Seen as the two triangles drawn between its corners: does it follow the relief closely enough?
            float a = Rise(x, y), b = Rise(x + size, y), c = Rise(x, y + size), d = Rise(x + size, y + size);
            for (int j = 0; j <= size; j++)
            {
                for (int k = 0; k <= size; k++)
                {
                    float u = (float)k / size, v = (float)j / size;
                    float flat = a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v;
                    if (MathF.Abs(Rise(x + k, y + j) - flat) > Tolerance)
                        return true;
                }
            }
            return false;
        }

        private int SizeAt(int x, int y) => x < 0 || y < 0 || x >= _width || y >= _height ? int.MaxValue : _size[y * _width + x];

        // Cuts again until no cell has a neighbour more than one cut finer.
        private void Balance()
        {
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int y = 0; y < _height; y++)
                {
                    for (int x = 0; x < _width; x++)
                    {
                        int size = _size[y * _width + x];
                        if (size < 4 || x % size != 0 || y % size != 0 || !TooCoarse(x, y, size))
                            continue;
                        int half = size / 2;
                        Fill(x, y, half);
                        Fill(x + half, y, half);
                        Fill(x, y + half, half);
                        Fill(x + half, y + half, half);
                        changed = true;
                    }
                }
            }
        }

        private bool TooCoarse(int x, int y, int size)
        {
            int limit = size / 2;
            for (int k = 0; k < size; k++)
            {
                if (SizeAt(x - 1, y + k) < limit || SizeAt(x + size, y + k) < limit
                    || SizeAt(x + k, y - 1) < limit || SizeAt(x + k, y + size) < limit)
                    return true;
            }
            return false;
        }

        private int Key(int x, int y) => y * (_width + 1) + x;

        private void Triangulate()
        {
            _points.Clear();
            _triangles.Clear();
            var ring = new List<int>(8);
            for (int y = 0; y < _height; y++)
            {
                for (int x = 0; x < _width; x++)
                {
                    int s = _size[y * _width + x];
                    if (x % s != 0 || y % s != 0)
                        continue;
                    int h = s / 2;
                    // Going round the cell; the middle of a side where the neighbour there is finer.
                    ring.Clear();
                    ring.Add(Key(x, y));
                    if (SizeAt(x, y - 1) < s)
                        ring.Add(Key(x + h, y));
                    ring.Add(Key(x + s, y));
                    if (SizeAt(x + s, y) < s)
                        ring.Add(Key(x + s, y + h));
                    ring.Add(Key(x + s, y + s));
                    if (SizeAt(x, y + s) < s)
                        ring.Add(Key(x + h, y + s));
                    ring.Add(Key(x, y + s));
                    if (SizeAt(x - 1, y) < s)
                        ring.Add(Key(x, y + h));
                    _points.UnionWith(ring);
                    if (ring.Count == 4)
                    {
                        // Cut along the diagonal whose ends are closest in height.
                        if (MathF.Abs(Rise(x, y) - Rise(x + s, y + s)) <= MathF.Abs(Rise(x + s, y) - Rise(x, y + s)))
                        {
                            _triangles.Add((ring[0], ring[1], ring[2]));
                            _triangles.Add((ring[0], ring[2], ring[3]));
                        }
                        else
                        {
                            _triangles.Add((ring[0], ring[1], ring[3]));
                            _triangles.Add((ring[1], ring[2], ring[3]));
                        }
                        continue;
                    }
                    int centre = Key(x + h, y + h);
                    _points.Add(centre);
                    for (int i = 0; i < ring.Count; i++)
                        _triangles.Add((centre, ring[i], ring[(i + 1) % ring.Count]));
                }
            }
        }

        // Adds the points and triangles to the mesh.
        public void Write(Mesh mesh, Func<Vector2, int> point)
        {
            var index = new Dictionary<int, int>(_points.Count);
            int Index(int key)
            {
                if (!index.TryGetValue(key, out int i))
                    index[key] = i = point(Face(key % (_width + 1), key / (_width + 1)));
                return i;
            }
            var front = new Vector3(0, -1, 0);
            foreach (var (a, b, c) in _triangles)
                mesh.Triangle(Index(a), Index(b), Index(c), front);
        }
    }
}
