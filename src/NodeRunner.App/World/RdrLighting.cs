using System.Numerics;
using NodeRunner.Data.Native.Rdr;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// Light of the Red Dead Redemption map from the game's own weather files (RdrSkyhat): the hue of the sun (orange at
// dusk, bluish moon at night), of the sky's light and of the warm light bounced by the desert, on the game's days (the
// sun rises at about 5:50 and sets at about 18:50). How strong each light is stays NodeRunner's: the game's values only
// make sense with its own exposure.
internal static class RdrLighting
{
    private const float Sunrise = 5.8f, Sunset = 18.8f;

    public static SceneLighting Apply(RdrSkyhat skyhat, float hour, float fogDistance)
    {
        hour = ((hour % 24f) + 24f) % 24f;
        // NodeRunner's day (6:00 to 18:00) stretched over the game's, for where the sun stands and how strong it is.
        var lighting = SceneLighting.ForHour(SolarHour(hour), fogDistance);
        Vector3 Hued(string curve, Vector3 light) =>
            skyhat.Sample(curve, hour) is { } v && Luminance(new Vector3(v.X, v.Y, v.Z)) is var l and > 1e-3f
                ? new Vector3(v.X, v.Y, v.Z) * (Luminance(light) / l)
                : light;
        return lighting with
        {
            SunColor = Hued("TODLight/KeyColor", lighting.SunColor),
            SkyAmbient = Hued("FillLights/SkyColor", lighting.SkyAmbient),
            GroundAmbient = Hued("FillLights/BounceColor", lighting.GroundAmbient),
            Haze = Haze(skyhat, hour),
        };
    }

    // The weather's haze as the game's world shaders work it out (GameHaze): warm near the camera, bluer and darker far
    // away by day; at dusk the far haze goes dark against the bright sky.
    private static GameHaze? Haze(RdrSkyhat skyhat, float hour)
    {
        if (skyhat.Sample("Fog/FogDensityFinalFogOpacityColorBlendStartColorBlendEndKF", hour) is not { } fog
            || skyhat.Sample("Fog/NearColorKF", hour) is not { } near || skyhat.Sample("Fog/FarColorKF", hour) is not { } far
            || skyhat.Sample("SkyColorKF", hour) is not { } sky)
            return null;
        float start = skyhat.Value("Fog/fogStart") ?? 0f, end = skyhat.Value("Fog/fogEnd") ?? 0f;
        if (end <= start + 1f)
            return null;
        static Vector3 Rgb(Vector4 v) => new(v.X, v.Y, v.Z);
        return new GameHaze(Rgb(near), Rgb(far), Rgb(sky), MathF.Max(start, 0f), end, fog.Y, fog.Z, fog.W);
    }

    private static float Luminance(Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    // The game's hour -> the hour of NodeRunner's sun at the same place in the sky (day: sunrise to sunset; night: the
    // rest of the turn).
    private static float SolarHour(float hour)
    {
        if (hour >= Sunrise && hour <= Sunset)
            return 6f + (hour - Sunrise) / (Sunset - Sunrise) * 12f;
        float sinceSunset = hour > Sunset ? hour - Sunset : hour + 24f - Sunset;
        return (18f + sinceSunset / (24f - (Sunset - Sunrise)) * 12f) % 24f;
    }
}
