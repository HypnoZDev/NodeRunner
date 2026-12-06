using System.Numerics;

namespace NodeRunner.Data.Water;

// The three lists of a water file.
public enum WaterKind
{
    Surface,

    Calm,

    Waves,
}

// An item of a game water file: the file (index in WaterMap.WaterFiles), its list and its number in that list.
public readonly record struct WaterRef(int File, WaterKind Kind, int Index);

// An item of a water file with every value it holds: a water surface (height, shape, options), a calm zone (how much
// the waves are damped) or a zone of waves rolling in (size, direction). Values are kept as in the file.
public readonly record struct WaterArea(WaterKind Kind, float MinX, float MaxX, float MinY, float MaxY)
{
    public float Z { get; init; }

    public WaterQuadShape Shape { get; init; }

    public bool Invisible { get; init; }

    public bool LimitedDepth { get; init; }

    public bool NoStencil { get; init; }

    // Transparency at the four corners (a1 to a4: 26 in most of the game).
    public int Alpha1 { get; init; }
    public int Alpha2 { get; init; }
    public int Alpha3 { get; init; }
    public int Alpha4 { get; init; }

    // Calm zone: 0 = flat, 1 = waves unchanged.
    public float Dampening { get; init; }

    // Zone of waves.
    public float Amplitude { get; init; }

    public Vector2 Direction { get; init; }

    public Vector2 Min => new(MinX, MinY);

    public Vector2 Max => new(MaxX, MaxY);

    public Vector2 Center => (Min + Max) * 0.5f;

    // Moved by (x, y) metres, and up by z for a surface.
    public WaterArea Moved(Vector3 by) => this with
    {
        MinX = MinX + by.X,
        MaxX = MaxX + by.X,
        MinY = MinY + by.Y,
        MaxY = MaxY + by.Y,
        Z = Kind == WaterKind.Surface ? Z + by.Z : Z,
    };

    // The game's water files only hold even whole metres for the sides: rounded to them, at least 2 m wide.
    public WaterArea Snapped()
    {
        static float Even(float v) => MathF.Round(v / 2f) * 2f;
        float minX = Even(MathF.Min(MinX, MaxX)), maxX = Even(MathF.Max(MinX, MaxX));
        float minY = Even(MathF.Min(MinY, MaxY)), maxY = Even(MathF.Max(MinY, MaxY));
        if (maxX <= minX)
            maxX = minX + 2f;
        if (maxY <= minY)
            maxY = minY + 2f;
        return this with { MinX = minX, MaxX = maxX, MinY = minY, MaxY = maxY };
    }

    public WaterQuad ToQuad() => new(MinX, MaxX, MinY, MaxY, Z, Enum.IsDefined(Shape) ? Shape : WaterQuadShape.Rectangle);

    public WaterCalming ToCalming() => new(MinX, MaxX, MinY, MaxY, Math.Clamp(Dampening, 0f, 1f));

    public WaterWave ToWave() => new(MinX, MaxX, MinY, MaxY, MathF.Max(Amplitude, 0f),
        Direction.LengthSquared() > 1e-6f ? Vector2.Normalize(Direction) : Vector2.UnitX);

    // Whether the area covers a point seen from above (a surface: its shape).
    public bool Contains(float x, float y) => Kind == WaterKind.Surface
        ? ToQuad().Contains(x, y)
        : x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}
