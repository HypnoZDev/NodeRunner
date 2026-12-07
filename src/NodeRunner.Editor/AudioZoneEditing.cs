using System.Numerics;
using NodeRunner.Data.Audio;

namespace NodeRunner.Editor;

// Moving, turning and resizing an ambient zone: its positioning shape (where its sounds are placed) and its activation
// box (where the player must be) go together; the activation box only keeps its own size.
public static class AudioZoneEditing
{
    public const float MinSize = 0.5f;

    // The activation shape is the positioning one again (most zones of the game): it follows the size changes too.
    public static bool SharesActivation(AmbientZone zone)
    {
        if (zone.Shape == AudioZoneShape.Line)
            return false;
        var a = zone.Activation;
        var p = zone.Positioning;
        return Vector3.Distance(a.Centre, p.Centre) <= 0.5f && Vector3.Distance(a.Size, p.Size) <= 0.5f && a.RotationDegrees == p.RotationDegrees;
    }

    // Centre of the positioning shape (the middle of a line).
    public static Vector3 Centre(AmbientZone zone) =>
        zone.Shape == AudioZoneShape.Line ? (zone.Positioning.Centre + zone.Positioning.Size) * 0.5f : zone.Positioning.Centre;

    public static AmbientZone Moved(AmbientZone zone, Vector3 delta)
    {
        var p = zone.Positioning;
        // A line keeps its second end in the size field.
        var positioning = zone.Shape == AudioZoneShape.Line ? p with { Centre = p.Centre + delta, Size = p.Size + delta } : p with { Centre = p.Centre + delta };
        return zone with { Positioning = positioning, Activation = zone.Activation with { Centre = zone.Activation.Centre + delta } };
    }

    // Turned around the vertical through the zone's centre by whole degrees.
    public static AmbientZone Turned(AmbientZone zone, float degrees)
    {
        if (degrees == 0f)
            return zone;
        var pivot = Centre(zone);
        var turn = Matrix4x4.CreateRotationZ(degrees * MathF.PI / 180f);
        Vector3 Around(Vector3 point) => pivot + Vector3.Transform(point - pivot, turn);
        var p = zone.Positioning;
        var positioning = zone.Shape switch
        {
            AudioZoneShape.Line => p with { Centre = Around(p.Centre), Size = Around(p.Size) },
            AudioZoneShape.Box => p with { RotationDegrees = Angle(p.RotationDegrees + degrees) },
            _ => p,
        };
        var a = zone.Activation;
        return zone with
        {
            Positioning = positioning,
            Activation = a with { Centre = Around(a.Centre), RotationDegrees = Angle(a.RotationDegrees + degrees) },
        };
    }

    // A box side pulled along its own axis (0 = X, 1 = Y, 2 = Z of the turned box; sign: which side), the other side staying.
    // A sphere: its radius changed by amount.
    public static AmbientZone Resized(AmbientZone zone, int axis, int sign, float amount)
    {
        var p = zone.Positioning;
        AudioZoneVolume positioning;
        if (zone.Shape == AudioZoneShape.Sphere)
            positioning = p with { Size = p.Size with { X = MathF.Max(MinSize, p.Size.X + amount) } };
        else if (zone.Shape == AudioZoneShape.Box)
        {
            float size = MathF.Max(MinSize, p.Size[axis] + amount);
            float grown = size - p.Size[axis];
            var newSize = p.Size;
            newSize[axis] = size;
            positioning = p with { Centre = p.Centre + AxisOf(p, axis) * (sign * grown * 0.5f), Size = newSize };
        }
        else
            return zone;
        bool shared = SharesActivation(zone);
        return zone with { Positioning = positioning, Activation = shared ? positioning : zone.Activation };
    }

    // One end of a line moved (0: start, 1: end).
    public static AmbientZone LineEndMoved(AmbientZone zone, int end, Vector3 delta)
    {
        if (zone.Shape != AudioZoneShape.Line)
            return zone;
        var p = zone.Positioning;
        return zone with { Positioning = end == 0 ? p with { Centre = p.Centre + delta } : p with { Size = p.Size + delta } };
    }

    // An axis of a box turned by its angle (counterclockwise seen from above, as the layer draws it).
    public static Vector3 AxisOf(AudioZoneVolume volume, int axis)
    {
        if (axis == 2)
            return Vector3.UnitZ;
        float r = volume.RotationDegrees * MathF.PI / 180f;
        var x = new Vector3(MathF.Cos(r), MathF.Sin(r), 0f);
        return axis == 0 ? x : new Vector3(-x.Y, x.X, 0f);
    }

    // Whole degrees in [0, 360).
    public static float Angle(float degrees)
    {
        float whole = MathF.Round(degrees) % 360f;
        return whole < 0f ? whole + 360f : whole;
    }
}
