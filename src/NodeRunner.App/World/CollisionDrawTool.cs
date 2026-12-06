using System.Numerics;
using NodeRunner.Data.Collisions;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Drawing new collision surfaces with clicks in the 3D view: 3 corners make a triangle, 4 a quadrilateral (two
// triangles). The first corner, on an existing collision surface, chooses the file and the material; the next ones may
// be in the air (at the height of the first corner). Corners snap to the collision corners near them.
// Shape Box, Sphere or Capsule: one click on a surface puts the shape there, standing on it, of the sizes below,
// facing the camera.
internal sealed class CollisionDrawTool(bool quad, CollisionShape shape = CollisionShape.Triangle)
{
    public const float SnapRadius = 0.3f;

    // Sizes of the next shapes (metres), kept while NodeRunner is open. Box: across, depth, height.
    public static Vector3 BoxSize = new(1f, 1f, 1f);
    public static float Radius = 0.5f;
    public static float Length = 2f;       // Capsule, from end to end.
    public static bool Upright = true;     // Capsule standing, or lying towards the camera.

    // File the new surfaces go into: null = the file of the surface clicked first; otherwise a file made by NodeRunner
    // (world space), made with the first surface put into it.
    public static string? Target;

    // The project Target was chosen in (another project: back to null).
    public static object? TargetProject;

    public bool Quad { get; } = quad && shape == CollisionShape.Triangle;

    public CollisionShape Shape { get; } = shape;

    public bool IsSolid => Shape != CollisionShape.Triangle;

    public int CornerCount => IsSolid ? 1 : Quad ? 4 : 3;

    public List<Vector3> Corners { get; } = [];

    public string? Path { get; private set; }
    public Matrix4x4 Placement { get; private set; } = Matrix4x4.Identity;
    public byte Material { get; private set; }

    // Where a click would put the next corner (world space), or null when it would not go anywhere.
    public Vector3? Next(CollisionLayer layer, Vector3 origin, Vector3 direction)
    {
        var hit = layer.RayHit(origin, direction);
        Vector3 point;
        if (IsSolid)
            return hit?.Point;
        if (hit is { } h)
            point = h.Point;
        else if (Corners.Count > 0 && MathF.Abs(direction.Z) > 1e-4f)
        {
            // In the air: on the level of the first corner.
            float t = (Corners[0].Z - origin.Z) / direction.Z;
            if (t <= 0f)
                return null;
            point = origin + direction * t;
        }
        else
            return null;
        var placed = Corners.Where(c => Vector3.DistanceSquared(c, point) < SnapRadius * SnapRadius).Cast<Vector3?>().FirstOrDefault();
        return placed ?? layer.NearestCorner(point, SnapRadius) ?? point;
    }

    // Adds a corner; the first one must be on a surface (it gives the file). True when it was taken.
    public bool Add(CollisionLayer layer, Vector3 origin, Vector3 direction)
    {
        if (Corners.Count == 0)
        {
            if (layer.RayHit(origin, direction) is not { } hit)
                return false;
            Path = Target ?? hit.Path;
            Placement = Target is null ? hit.Placement : Matrix4x4.Identity;
            Material = hit.Material;
        }
        if (Next(layer, origin, direction) is not { } point)
            return false;
        Corners.Add(point);
        return true;
    }

    public bool IsComplete => Corners.Count >= CornerCount && Path is not null;

    // The finished shape as triangles of the file (file space), turned towards the camera, then starts again.
    public CollisionAddEdit Finish(CollisionEdits edits, Vector3 camera, string description)
    {
        if (!Matrix4x4.Invert(Placement, out var toFile))
            toFile = Matrix4x4.Identity;
        if (IsSolid)
        {
            var solid = SolidAt(Corners[0], camera, Material);
            var points = solid.Points.Select(p => Vector3.Transform(p, toFile));
            Corners.Clear();
            return new CollisionAddEdit(edits, description, Path!, [solid with { Corners = [.. points.SelectMany(p => new[] { p.X, p.Y, p.Z })] }])
            {
                Creates = Target is not null && !edits.IsCreated(Path!),
            };
        }
        var c = Corners;
        List<(Vector3, Vector3, Vector3)> faces = Quad ? [(c[0], c[1], c[2]), (c[0], c[2], c[3])] : [(c[0], c[1], c[2])];
        var triangles = new List<CollisionTriangle>();
        foreach (var (a, b0, c0) in faces)
        {
            var (b, d) = (b0, c0);
            var normal = Vector3.Cross(b - a, d - a);
            if (normal.LengthSquared() < 1e-8f)
                continue; // Corners in a line: no surface.
            if (Vector3.Dot(normal, camera - (a + b + d) / 3f) < 0f)
                (b, d) = (d, b);
            triangles.Add(CollisionTriangle.Of(Vector3.Transform(a, toFile), Vector3.Transform(b, toFile), Vector3.Transform(d, toFile), Material, 0));
        }
        var edit = new CollisionAddEdit(edits, description, Path!, triangles) { Creates = Target is not null && !edits.IsCreated(Path!) };
        Corners.Clear();
        return edit;
    }

    // The shape standing on at (world space), turned towards the camera.
    public CollisionTriangle SolidAt(Vector3 at, Vector3 camera, byte material)
    {
        var forward = at - camera;
        forward.Z = 0;
        forward = forward.LengthSquared() > 1e-6f ? Vector3.Normalize(forward) : Vector3.UnitY;
        var right = new Vector3(forward.Y, -forward.X, 0);
        float radius = MathF.Max(Radius, 0.01f);
        switch (Shape)
        {
            case CollisionShape.Box:
                var half = Vector3.Max(BoxSize, new Vector3(0.01f)) * 0.5f;
                return CollisionTriangle.Box(at + Vector3.UnitZ * half.Z, right * half.X, forward * half.Y, Vector3.UnitZ * half.Z, material, 0);
            case CollisionShape.Sphere:
                return CollisionTriangle.Sphere(at + Vector3.UnitZ * radius, radius, material, 0);
            default:
                float length = MathF.Max(Length, 2 * radius);
                if (Upright)
                    return CollisionTriangle.Capsule(at + Vector3.UnitZ * radius, at + Vector3.UnitZ * (length - radius), radius, material, 0);
                var middle = at + Vector3.UnitZ * radius;
                var reach = forward * (length * 0.5f - radius);
                return CollisionTriangle.Capsule(middle - reach, middle + reach, radius, material, 0);
        }
    }
}
