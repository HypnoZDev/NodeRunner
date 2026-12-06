using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeRunner.Data.Collisions;

// Polygons moved by hand: their corners, and the corners of any other polygon at the same place (so that the surfaces
// around stay joined), go through Matrix (file space, row-vector convention, 16 floats). Corner 0 to 2: only that
// corner of the one triangle in Polygons moves (with the corners at the same place).
public sealed record CollisionMove(int[] Polygons, float[] Matrix)
{
    public int Corner { get; init; } = -1;

    public static CollisionMove Of(IEnumerable<int> polygons, Matrix4x4 m) => new([.. polygons.Order()],
        [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44]);

    public static CollisionMove OfCorner(int triangle, int corner, Matrix4x4 m) => Of([triangle], m) with { Corner = corner };

    [JsonIgnore]
    public bool IsCorner => Corner is >= 0 and < 3 && Polygons.Length == 1;

    [JsonIgnore]
    public Matrix4x4 Transform => Matrix.Length == 16
        ? new(Matrix[0], Matrix[1], Matrix[2], Matrix[3], Matrix[4], Matrix[5], Matrix[6], Matrix[7],
            Matrix[8], Matrix[9], Matrix[10], Matrix[11], Matrix[12], Matrix[13], Matrix[14], Matrix[15])
        : Matrix4x4.Identity;

    // The vertices after these moves, in order. Indices / polygons: those of a CollisionMesh.
    public static Vector3[] MoveVertices(IReadOnlyList<Vector3> vertices, IReadOnlyList<int> indices, IReadOnlyList<int> polygons,
        IEnumerable<CollisionMove> moves)
    {
        var result = vertices.ToArray();
        foreach (var move in moves)
        {
            var moved = move.Polygons.ToHashSet();
            var places = new HashSet<Vector3>();
            for (int t = 0; t < polygons.Count && t * 3 + 2 < indices.Count; t++)
            {
                if (!moved.Contains(polygons[t]))
                    continue;
                if (move.IsCorner)
                {
                    places.Add(result[indices[t * 3 + move.Corner]]);
                    break;
                }
                for (int k = 0; k < 3; k++)
                    places.Add(result[indices[t * 3 + k]]);
            }
            if (places.Count == 0)
                continue;
            var m = move.Transform;
            for (int i = 0; i < result.Length; i++)
            {
                if (places.Contains(result[i]))
                    result[i] = Vector3.Transform(result[i], m);
            }
        }
        return result;
    }
}

// A door-sized opening cut through the triangles of a collision file (file space), kept as plain numbers.
public sealed record CollisionOpening(float[] Bottom, float[] Normal, float Width, float Height, float Depth)
{
    public static CollisionOpening Of(Models.Opening o) =>
        new([o.Bottom.X, o.Bottom.Y, o.Bottom.Z], [o.Normal.X, o.Normal.Y, o.Normal.Z], o.Width, o.Height, o.Depth);

    [JsonIgnore]
    public Models.Opening Value => new(At(Bottom), At(Normal), Width, Height, Depth);

    private static Vector3 At(float[] v) => v.Length == 3 ? new(v[0], v[1], v[2]) : Vector3.UnitY;
}

// The kinds of polygon that can be added, as the game stores them in a geometry.
public enum CollisionShape { Triangle, Box, Sphere, Capsule }

// A polygon added by hand to a collision file (file space): a triangle (3 corners), a box (4 of its corners, every
// other one, as the game stores it), a sphere (its centre) or a capsule (the centres of its two ends), with its
// material and options.
public sealed record CollisionTriangle(float[] Corners, byte Material, ushort Flags)
{
    public CollisionShape Shape { get; init; }

    // Sphere and capsule.
    public float Radius { get; init; }

    public static CollisionTriangle Of(Vector3 a, Vector3 b, Vector3 c, byte material, ushort flags) =>
        new([a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z], material, flags);

    public static CollisionTriangle Box(Vector3 center, Vector3 halfX, Vector3 halfY, Vector3 halfZ, byte material, ushort flags) =>
        new(Floats(center + halfX + halfY + halfZ, center + halfX - halfY - halfZ, center - halfX + halfY - halfZ, center - halfX - halfY + halfZ),
            material, flags) { Shape = CollisionShape.Box };

    public static CollisionTriangle Sphere(Vector3 center, float radius, byte material, ushort flags) =>
        new(Floats(center), material, flags) { Shape = CollisionShape.Sphere, Radius = radius };

    public static CollisionTriangle Capsule(Vector3 a, Vector3 b, float radius, byte material, ushort flags) =>
        new(Floats(a, b), material, flags) { Shape = CollisionShape.Capsule, Radius = radius };

    public static int CornerCount(CollisionShape shape) => shape switch
    {
        CollisionShape.Box => 4,
        CollisionShape.Sphere => 1,
        CollisionShape.Capsule => 2,
        _ => 3,
    };

    [JsonIgnore]
    public bool IsValid => Corners.Length == CornerCount(Shape) * 3 && (Shape is CollisionShape.Triangle or CollisionShape.Box || Radius > 0);

    [JsonIgnore]
    public Vector3 A => Corner(0);
    [JsonIgnore]
    public Vector3 B => Corner(1);
    [JsonIgnore]
    public Vector3 C => Corner(2);

    [JsonIgnore]
    public Vector3[] Points => [.. Enumerable.Range(0, Corners.Length / 3).Select(Corner)];

    private Vector3 Corner(int k) => k * 3 + 2 < Corners.Length ? new(Corners[k * 3], Corners[k * 3 + 1], Corners[k * 3 + 2]) : Vector3.Zero;

    private static float[] Floats(params Vector3[] points) => [.. points.SelectMany(p => new[] { p.X, p.Y, p.Z })];
}

// An added polygon as it is now (moved, its material and options changed since), numbered like a polygon. A, B, C, D:
// its corners in the order of CollisionTriangle (unused ones zero).
public readonly record struct PlacedTriangle(int Number, Vector3 A, Vector3 B, Vector3 C, byte Material, ushort Flags)
{
    public CollisionShape Shape { get; init; }
    public Vector3 D { get; init; }
    public float Radius { get; init; }

    // Adds it to a mesh being built (numbered, with its options).
    public void AddTo(CollisionMeshBuilder builder)
    {
        builder.Polygon = Number;
        builder.Flags = Flags;
        switch (Shape)
        {
            case CollisionShape.Box: builder.AddBoxFromCorners(A, B, C, D, Material); break;
            case CollisionShape.Sphere: builder.AddSphere(A, Radius, Material); break;
            case CollisionShape.Capsule: builder.AddCapsule(A, B, Radius, Material); break;
            default: builder.AddTriangle(A, B, C, Material); break;
        }
    }
}

// Changes made by hand to one collision file: polygons moved, removed and given new materials, numbered as in the game's
// file (CollisionMesh.Polygons), so they can be applied again to the original at any time; then openings cut through it.
public sealed class CollisionFileEdit
{
    public HashSet<int> Removed { get; init; } = [];

    // Polygon -> material index of materials.dat.
    public Dictionary<int, byte> Materials { get; init; } = [];

    // Polygon -> options of its surface (CollisionFlags).
    public Dictionary<int, ushort> Flags { get; init; } = [];

    // In the order they were made.
    public List<CollisionMove> Moves { get; init; } = [];

    // Cut after every other change, in the order they were made.
    public List<CollisionOpening> Openings { get; init; } = [];

    // Added after everything else; the polygon number of the i-th one is AddedBase + i (removed, moved, given another
    // material or other options by number like the file's own polygons).
    public List<CollisionTriangle> Added { get; init; } = [];

    public const int AddedBase = 1 << 30;

    // A file made by NodeRunner (not in the game): only its added polygons, written again from nothing at every save.
    public bool Created { get; set; }

    // The added polygons as they are now, without those removed. A corner moved alone takes along the corners of the
    // other added polygons at the same place.
    public IEnumerable<PlacedTriangle> AddedNow()
    {
        if (Added.Count == 0)
            yield break;
        var corners = Added.Select(t => t.Points).ToArray();
        foreach (var move in Moves)
        {
            var m = move.Transform;
            if (move.IsCorner)
            {
                int i = move.Polygons[0] - AddedBase;
                if (i < 0 || i >= corners.Length || move.Corner >= corners[i].Length)
                    continue;
                var place = corners[i][move.Corner];
                foreach (var points in corners)
                {
                    for (int k = 0; k < points.Length; k++)
                    {
                        if (points[k] == place)
                            points[k] = Vector3.Transform(place, m);
                    }
                }
                continue;
            }
            foreach (int number in move.Polygons)
            {
                int i = number - AddedBase;
                if (i < 0 || i >= corners.Length)
                    continue;
                for (int k = 0; k < corners[i].Length; k++)
                    corners[i][k] = Vector3.Transform(corners[i][k], m);
            }
        }
        for (int i = 0; i < Added.Count; i++)
        {
            int number = AddedBase + i;
            var t = Added[i];
            if (Removed.Contains(number) || !t.IsValid)
                continue;
            var p = corners[i];
            Vector3 At(int k) => k < p.Length ? p[k] : Vector3.Zero;
            yield return new PlacedTriangle(number, At(0), At(1), At(2), Materials.GetValueOrDefault(number, t.Material), Flags.GetValueOrDefault(number, t.Flags))
            {
                Shape = t.Shape,
                D = At(3),
                Radius = t.Radius,
            };
        }
    }

    [JsonIgnore]
    public bool IsEmpty => Removed.Count == 0 && Materials.Count == 0 && Flags.Count == 0 && Moves.Count == 0 && Openings.Count == 0 && Added.Count == 0;

    public CollisionFileEdit Copy() => new() { Removed = [.. Removed], Materials = new(Materials), Flags = new(Flags), Moves = [.. Moves], Openings = [.. Openings], Added = [.. Added], Created = Created };

    // The mesh as the game will see it: polygons moved, removed ones left out, new materials applied, openings cut (the
    // pieces left around them have no polygon number). withMoves false: the mesh is already moved (read from the moved
    // file, exact even for the round shapes sharing a moved corner).
    public CollisionMesh Apply(CollisionMesh mesh, bool withMoves = true)
    {
        var result = ApplyChanges(mesh, withMoves);
        foreach (var opening in Openings)
            result = Cut(result, opening.Value);
        return Append(result, AddedNow().ToList());
    }

    private static CollisionMesh Append(CollisionMesh mesh, List<PlacedTriangle> added)
    {
        if (added.Count == 0)
            return mesh;
        var vertices = mesh.Vertices.ToList();
        var indices = mesh.Indices.ToList();
        var materials = mesh.Materials.ToList();
        var flags = Enumerable.Range(0, mesh.TriangleCount).Select(mesh.FlagsOf).ToList();
        var polygons = mesh.Polygons.Count == mesh.TriangleCount ? mesh.Polygons.ToList() : Enumerable.Repeat(-1, mesh.TriangleCount).ToList();
        // A file with nothing else (made by NodeRunner): its box is the one of its shapes.
        var (min, max) = mesh.TriangleCount > 0 ? (mesh.BoundsMin, mesh.BoundsMax) : (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        var builder = new CollisionMeshBuilder();
        foreach (var t in added)
            t.AddTo(builder);
        if (builder.Build() is { } shapes)
        {
            int first = vertices.Count;
            vertices.AddRange(shapes.Vertices);
            indices.AddRange(shapes.Indices.Select(i => first + i));
            materials.AddRange(shapes.Materials);
            flags.AddRange(Enumerable.Range(0, shapes.TriangleCount).Select(shapes.FlagsOf));
            polygons.AddRange(shapes.Polygons);
            min = Vector3.Min(min, shapes.BoundsMin);
            max = Vector3.Max(max, shapes.BoundsMax);
        }
        return new CollisionMesh
        {
            BoundsMin = min,
            BoundsMax = max,
            Vertices = vertices,
            Indices = indices,
            Materials = materials,
            Polygons = polygons,
            Flags = flags,
        };
    }

    private static CollisionMesh Cut(CollisionMesh mesh, Models.Opening opening)
    {
        var cut = Models.WallOpening.Cut(mesh.Vertices, mesh.Indices, opening);
        if (cut.IsEmpty)
            return mesh;
        var removed = cut.Removed.ToHashSet();
        var vertices = mesh.Vertices.ToList();
        var indices = new List<int>(mesh.Indices.Count + cut.Indices.Count);
        var materials = new List<byte>(mesh.Materials.Count + cut.Indices.Count / 3);
        var polygons = new List<int>(mesh.Polygons.Count + cut.Indices.Count / 3);
        var flags = new List<ushort>(mesh.TriangleCount + cut.Indices.Count / 3);
        bool numbered = mesh.Polygons.Count == mesh.TriangleCount;
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            if (removed.Contains(t))
                continue;
            indices.AddRange([mesh.Indices[t * 3], mesh.Indices[t * 3 + 1], mesh.Indices[t * 3 + 2]]);
            materials.Add(mesh.Materials[t]);
            flags.Add(mesh.FlagsOf(t));
            if (numbered)
                polygons.Add(mesh.Polygons[t]);
        }
        int first = vertices.Count;
        foreach (var (t, w) in cut.Vertices)
        {
            vertices.Add(mesh.Vertices[mesh.Indices[t * 3]] * w.X + mesh.Vertices[mesh.Indices[t * 3 + 1]] * w.Y
                + mesh.Vertices[mesh.Indices[t * 3 + 2]] * w.Z);
        }
        for (int k = 0; k + 2 < cut.Indices.Count; k += 3)
        {
            indices.AddRange([first + cut.Indices[k], first + cut.Indices[k + 1], first + cut.Indices[k + 2]]);
            materials.Add(mesh.Materials[cut.Vertices[cut.Indices[k]].Triangle]);
            flags.Add(mesh.FlagsOf(cut.Vertices[cut.Indices[k]].Triangle));
            if (numbered)
                polygons.Add(-1);
        }
        return new CollisionMesh
        {
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
            Vertices = vertices,
            Indices = indices,
            Materials = materials,
            Polygons = polygons,
            Flags = flags,
        };
    }

    private CollisionMesh ApplyChanges(CollisionMesh mesh, bool withMoves)
    {
        bool move = withMoves && Moves.Count > 0;
        if ((Removed.Count == 0 && Materials.Count == 0 && Flags.Count == 0 && !move) || mesh.Polygons.Count != mesh.TriangleCount)
            return mesh;
        var vertices = move ? CollisionMove.MoveVertices(mesh.Vertices, mesh.Indices, mesh.Polygons, Moves) : mesh.Vertices;
        var indices = new List<int>(mesh.Indices.Count);
        var materials = new List<byte>(mesh.TriangleCount);
        var polygons = new List<int>(mesh.TriangleCount);
        var flags = new List<ushort>(mesh.TriangleCount);
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            int polygon = mesh.Polygons[t];
            if (polygon >= 0 && Removed.Contains(polygon))
                continue;
            indices.Add(mesh.Indices[t * 3]);
            indices.Add(mesh.Indices[t * 3 + 1]);
            indices.Add(mesh.Indices[t * 3 + 2]);
            materials.Add(polygon >= 0 && Materials.TryGetValue(polygon, out byte m) ? m : mesh.Materials[t]);
            flags.Add(polygon >= 0 && Flags.TryGetValue(polygon, out ushort f) ? f : mesh.FlagsOf(t));
            polygons.Add(polygon);
        }
        var (min, max) = (mesh.BoundsMin, mesh.BoundsMax);
        if (move)
        {
            foreach (var v in vertices)
            {
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }
        return new CollisionMesh
        {
            BoundsMin = min,
            BoundsMax = max,
            Vertices = vertices,
            Indices = indices,
            Materials = materials,
            Polygons = polygons,
            Flags = flags,
        };
    }
}

// Hand changes to the collision files of a project, by file path in the game's archives.
public sealed class CollisionEdits
{
    private readonly Dictionary<string, CollisionFileEdit> _files = new(StringComparer.OrdinalIgnoreCase);

    // Incremented by every change: layers compare it to rebuild what they show.
    public int Revision { get; private set; }

    public IReadOnlyDictionary<string, CollisionFileEdit> Files => _files;

    public CollisionFileEdit? For(string path) => _files.TryGetValue(path, out var edit) && !edit.IsEmpty ? edit : null;

    public CollisionMesh Apply(string path, CollisionMesh mesh) => For(path)?.Apply(mesh) ?? mesh;

    public void SetRemoved(string path, IEnumerable<int> polygons, bool removed)
    {
        var edit = Get(path);
        foreach (int polygon in polygons)
        {
            if (removed)
                edit.Removed.Add(polygon);
            else
                edit.Removed.Remove(polygon);
        }
        Changed(path);
    }

    // material null = back to the game's material.
    public void SetMaterial(string path, int polygon, byte? material)
    {
        var edit = Get(path);
        if (material is { } m)
            edit.Materials[polygon] = m;
        else
            edit.Materials.Remove(polygon);
        Changed(path);
    }

    // flags null = back to the game's options.
    public void SetFlags(string path, int polygon, ushort? flags)
    {
        var edit = Get(path);
        if (flags is { } f)
            edit.Flags[polygon] = f;
        else
            edit.Flags.Remove(polygon);
        Changed(path);
    }

    // create: the file is made by NodeRunner (CollisionFileEdit.Created).
    public void AddTriangles(string path, IEnumerable<CollisionTriangle> triangles, bool create = false)
    {
        var edit = Get(path);
        edit.Added.AddRange(triangles);
        edit.Created |= create;
        Changed(path);
    }

    // The last count triangles added to the file are taken back; uncreate: those that made the file.
    public void RemoveLastTriangles(string path, int count, bool uncreate = false)
    {
        if (_files.TryGetValue(path, out var edit))
        {
            edit.Added.RemoveRange(Math.Max(0, edit.Added.Count - count), Math.Min(count, edit.Added.Count));
            if (uncreate)
                edit.Created = false;
        }
        Changed(path);
    }

    public bool IsCreated(string path) => _files.TryGetValue(path, out var edit) && edit.Created;

    // The files made by NodeRunner.
    public IEnumerable<string> CreatedFiles => _files.Where(f => f.Value.Created).Select(f => f.Key);

    public int AddedCount(string path) => _files.TryGetValue(path, out var edit) ? edit.Added.Count : 0;

    public ushort? FlagsOf(string path, int polygon) =>
        _files.TryGetValue(path, out var edit) && edit.Flags.TryGetValue(polygon, out ushort f) ? f : null;

    public void AddMove(string path, CollisionMove move)
    {
        Get(path).Moves.Add(move);
        Changed(path);
    }

    // The last time this move was made is taken back.
    public void RemoveMove(string path, CollisionMove move)
    {
        if (_files.TryGetValue(path, out var edit) && edit.Moves.LastIndexOf(move) is var i and >= 0)
            edit.Moves.RemoveAt(i);
        Changed(path);
    }

    public void AddOpening(string path, CollisionOpening opening)
    {
        Get(path).Openings.Add(opening);
        Changed(path);
    }

    public void RemoveOpening(string path, CollisionOpening opening)
    {
        if (_files.TryGetValue(path, out var edit) && edit.Openings.FindLastIndex(o => ReferenceEquals(o, opening)) is var i and >= 0)
            edit.Openings.RemoveAt(i);
        Changed(path);
    }

    public byte? MaterialOf(string path, int polygon) =>
        _files.TryGetValue(path, out var edit) && edit.Materials.TryGetValue(polygon, out byte m) ? m : null;

    public bool IsRemoved(string path, int polygon) =>
        _files.TryGetValue(path, out var edit) && edit.Removed.Contains(polygon);

    public void Clear()
    {
        _files.Clear();
        Revision++;
    }

    private CollisionFileEdit Get(string path)
    {
        if (!_files.TryGetValue(path, out var edit))
            _files[path] = edit = new CollisionFileEdit();
        return edit;
    }

    private void Changed(string path)
    {
        if (_files.TryGetValue(path, out var edit) && edit.IsEmpty)
            _files.Remove(path);
        Revision++;
    }

    public const string FileName = "collisions.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // Saved in the project (collisions.json): the .ybn files are rebuilt from the game's files with these changes.
    public string ToJson() => JsonSerializer.Serialize(
        new SavedEdits(1, _files.Where(f => !f.Value.IsEmpty).ToDictionary(f => f.Key, f => f.Value)), JsonOptions);

    public static CollisionEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException("collisions.json vide.");
        var edits = new CollisionEdits();
        foreach (var (path, edit) in saved.Files ?? [])
        {
            if (!edit.IsEmpty)
                edits._files[path] = edit;
        }
        return edits;
    }

    private sealed record SavedEdits(int Format, Dictionary<string, CollisionFileEdit>? Files);
}
