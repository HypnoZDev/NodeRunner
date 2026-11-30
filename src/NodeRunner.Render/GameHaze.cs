using System.Numerics;

namespace NodeRunner.Render;

// Haze worked out as in Red Dead Redemption's world shaders: how much it hides grows in a straight line from Start to End
// (metres) up to Opacity; its colour goes from Near to Far while that amount goes from BlendStart to BlendEnd. Near, Far
// and Sky are the game's linear colours: the haze keeps how bright Near and Far are next to the game's Sky, at the
// brightness of the scene's fog colour (SceneLighting.Horizon), so it follows NodeRunner's light and exposure.
public readonly record struct GameHaze(Vector3 Near, Vector3 Far, Vector3 Sky, float Start, float End, float Opacity,
    float BlendStart, float BlendEnd)
{
    // HLSL shared by the shaders that draw it, after their constants Haze, HazeNear and HazeFar (Constants below).
    internal const string Shader = @"
// The game's haze (Haze.w > 0): how much it hides at distance; everything at the fog distance, where drawing stops.
float GameHazeAmount(float distance, float fogDistance, out float blend)
{
    float amount = min(saturate((distance - Haze.x) * Haze.y), Haze.z);
    blend = saturate((amount - HazeNear.a) * HazeFar.a);
    return max(amount, saturate((distance - 0.85f * fogDistance) / (0.15f * fogDistance)));
}

// Its colour at the brightness of the fog (Haze.w: how much the game's colours count), then the fog's colour as drawing
// stops (the sky behind).
float3 GameHazeColor(float distance, float fogDistance, float blend, float3 fog)
{
    float3 game = lerp(HazeNear.rgb, HazeFar.rgb, blend) * dot(fog, float3(0.2126f, 0.7152f, 0.0722f));
    float3 color = lerp(fog, game, Haze.w);
    return lerp(color, fog, saturate((distance - 0.85f * fogDistance) / (0.15f * fogDistance)));
}
";

    // Haze (x: start, y: 1 / length, z: opacity, w: share of the game's colours, 0 = none), HazeNear (colour, a: blend
    // start), HazeFar (colour, a: 1 / blend length); all zero without a haze. Colours compared with the game's sky,
    // made display colours outside an HDR image.
    internal static (Vector4 Haze, Vector4 Near, Vector4 Far) Constants(SceneLighting lighting)
    {
        if (lighting.Haze is not { } haze || lighting.FogDistance <= 0f)
            return default;
        Vector3 Shown(Vector3 c) => lighting.IsHdr ? Vector3.Max(c, Vector3.Zero)
            : new Vector3(MathF.Pow(MathF.Max(c.X, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(c.Y, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(c.Z, 0f), 1f / 2.2f));
        // The game's colours fade out as its sky goes dark (night): their ratios mean little there.
        float sky = Luminance(haze.Sky), skyShown = Luminance(Shown(haze.Sky));
        float share = Math.Clamp((sky - 0.01f) / 0.04f, 0.001f, 1f);
        var near = skyShown > 1e-4f ? Shown(haze.Near) / skyShown : Vector3.One;
        var far = skyShown > 1e-4f ? Shown(haze.Far) / skyShown : Vector3.One;
        return (new Vector4(haze.Start, 1f / MathF.Max(haze.End - haze.Start, 1f), Math.Clamp(haze.Opacity, 0f, 1f), share),
            new Vector4(near, haze.BlendStart), new Vector4(far, 1f / MathF.Max(haze.BlendEnd - haze.BlendStart, 1e-3f)));
    }

    private static float Luminance(Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;
}
