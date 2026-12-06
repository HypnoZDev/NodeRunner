using System.Numerics;

namespace NodeRunner.Data.Maps;

// A batch of grass tufts of a map file: one model (archetype) repeated many times inside a box. Each tuft is kept as
// the file stores it (InstanceSize bytes): position as 3 fractions of the box (16 bits each), slope of the ground
// (normal x and y, 8 bits each), colour of the ground (RGB), size (fraction of ScaleRange) and occlusion.
public sealed class GrassBatch
{
    public const int InstanceSize = 16;

    public required uint ArchetypeHash { get; init; }
    public required Vector3 Min { get; init; }
    public required Vector3 Max { get; init; }

    // x: smallest size, y: largest, z: random change of size (share of y).
    public required Vector3 ScaleRange { get; init; }

    // Tufts farther than this from the camera are not drawn.
    public required float LodDistance { get; init; }

    // Beyond FadeStart, fewer and fewer tufts are drawn: at LodDistance, InstanceFadeRange of them (share) are gone.
    public float FadeStart { get; init; }
    public float InstanceFadeRange { get; init; }

    // Share of the tufts drawn at a distance (their order in the file is random: the first ones are kept).
    public float KeptAt(float distance) =>
        1f - InstanceFadeRange * Math.Clamp((distance - FadeStart) / MathF.Max(LodDistance - FadeStart, 1f), 0f, 1f);

    // 0: tufts stand straight up, 1: they lean with the slope of the ground.
    public required float OrientToTerrain { get; init; }

    public required byte[] Instances { get; init; }

    public int Count => Instances.Length / InstanceSize;

    public Vector3 Position(int i)
    {
        var bytes = Instances.AsSpan(i * InstanceSize);
        var fraction = new Vector3(BitConverter.ToUInt16(bytes), BitConverter.ToUInt16(bytes[2..]), BitConverter.ToUInt16(bytes[4..])) / 65535f;
        return Min + (Max - Min) * fraction;
    }
}
