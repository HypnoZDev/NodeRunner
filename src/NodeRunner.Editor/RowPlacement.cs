using System.Numerics;

namespace NodeRunner.Editor;

// A row of modules (fence, wall, rail...) extending one already placed: each copy starts exactly where the one
// before it ends. The seam is the middle of the bottom of the box's end, on the module's longest horizontal axis,
// so an origin off-centre in the model does not open gaps.
public static class RowPlacement
{
    public const int MaxModules = 200;

    // Steepest slope followed (sine of the angle): about 64 degrees.
    private const float MaxClimb = 0.9f;

    public readonly record struct Module(Vector3 Position, Quaternion Orientation);

    // Axis: 0 = local X, 1 = local Y. Step: length of one module. Reach: horizontal length of the row; Remaining:
    // from its end to the target (negative: past it).
    public sealed record Layout(IReadOnlyList<Module> Modules, int Axis, float Step, Vector3 Seam, Vector2 Direction, float Reach, float Remaining);

    public static int AxisOf(Vector3 min, Vector3 max) => max.X - min.X >= max.Y - min.Y ? 0 : 1;

    // From the module at position / orientation / scale with box (min, max), towards target (only its horizontal
    // place counts): on the side of the target, turned by turnDegrees around the seam. ground: height of the ground
    // under a point (null: unknown there); without it the row stays level. Null when the module has no length.
    public static Layout? Build(Vector3 position, Quaternion orientation, Vector3 scale, Vector3 min, Vector3 max, Vector3 target,
        float turnDegrees, Func<Vector3, float?>? ground)
    {
        int axis = AxisOf(min, max);
        var lo = min * scale;
        var hi = max * scale;
        float step = axis == 0 ? hi.X - lo.X : hi.Y - lo.Y;
        if (step < 0.05f)
            return null;
        var centre = (lo + hi) * 0.5f;
        var start = axis == 0 ? new Vector3(lo.X, centre.Y, lo.Z) : new Vector3(centre.X, lo.Y, lo.Z);
        var end = axis == 0 ? new Vector3(hi.X, centre.Y, lo.Z) : new Vector3(centre.X, hi.Y, lo.Z);
        var worldStart = position + Vector3.Transform(start, orientation);
        var worldEnd = position + Vector3.Transform(end, orientation);

        var along = Vector3.Transform(axis == 0 ? Vector3.UnitX : Vector3.UnitY, orientation);
        var flat = new Vector2(along.X, along.Y);
        if (flat.Length() < 0.1f)
            return null;
        flat = Vector2.Normalize(flat);
        var middle = (worldStart + worldEnd) * 0.5f;
        bool forward = Vector2.Dot(new Vector2(target.X - middle.X, target.Y - middle.Y), flat) >= 0f;
        var seam = forward ? worldEnd : worldStart;

        // The copies' axis, turned at the seam; the row goes along it, or against it when extending backwards.
        float yaw = MathF.Atan2(flat.Y, flat.X) + turnDegrees * MathF.PI / 180f;
        var axisDirection = new Vector2(MathF.Cos(yaw), MathF.Sin(yaw));
        var direction = forward ? axisDirection : -axisDirection;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, axis == 0 ? yaw : yaw - MathF.PI / 2f);
        var anchor = forward ? start : end;

        float wanted = Vector2.Dot(new Vector2(target.X - seam.X, target.Y - seam.Y), direction);
        float? lift = ground?.Invoke(seam) is { } g ? seam.Z - g : null;

        var modules = new List<Module>();
        var at = seam;
        float reach = 0f;
        while (modules.Count < MaxModules)
        {
            var (run, rise) = Slope(at, direction, step, lift, ground);
            // A module goes in when more than half of it is before the target.
            if (reach + run * 0.5f > wanted)
                break;
            float climb = MathF.Asin(rise / step);
            float tilt = forward ? climb : -climb;
            var tilted = axis == 0 ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, -tilt) : Quaternion.CreateFromAxisAngle(Vector3.UnitX, tilt);
            var rotation = Quaternion.Normalize(turn * tilted);
            modules.Add(new Module(at - Vector3.Transform(anchor, rotation), rotation));
            at += new Vector3(direction * run, rise);
            reach += run;
        }
        return new Layout(modules, axis, step, seam, direction, reach, wanted - reach);
    }

    // How far a module starting at "at" goes flat and how much it climbs to keep its lift above the ground.
    private static (float Run, float Rise) Slope(Vector3 at, Vector2 direction, float step, float? lift, Func<Vector3, float?>? ground)
    {
        if (lift is not { } above || ground is null)
            return (step, 0f);
        float run = step, rise = 0f;
        for (int i = 0; i < 4; i++)
        {
            var flat = new Vector2(at.X, at.Y) + direction * run;
            // Looked for from above the highest the module could reach.
            if (ground(new Vector3(flat, at.Z + step)) is not { } g)
                break;
            rise = Math.Clamp(g + above - at.Z, -step * MaxClimb, step * MaxClimb);
            run = MathF.Sqrt(step * step - rise * rise);
        }
        return (run, rise);
    }
}
