using System.Numerics;
using NodeRunner.Render;

namespace NodeRunner.Tests;

public class GameHazeTests
{
    private static readonly GameHaze Noon = new(new Vector3(0.99f, 0.57f, 0.54f), new Vector3(0.31f, 0.39f, 0.52f),
        new Vector3(0.45f, 0.56f, 1f), 0f, 2608f, 0.76f, 0.185f, 0.733f);

    [Fact]
    public void Without_a_game_haze_the_shaders_keep_their_own_fog()
    {
        var lighting = SceneLighting.ForHour(12f, 4000f);
        Assert.Equal(default, GameHaze.Constants(lighting));
        Assert.Equal(default, GameHaze.Constants(lighting.ForHdr()));
    }

    [Fact]
    public void Fog_turned_off_turns_the_haze_off()
    {
        var lighting = SceneLighting.ForHour(12f, 0f) with { Haze = Noon };
        Assert.Equal(default, GameHaze.Constants(lighting));
    }

    [Fact]
    public void Haze_keeps_the_game_distances_and_brightness_next_to_its_sky()
    {
        var (haze, near, far) = GameHaze.Constants(SceneLighting.ForHour(12f, 4000f).ForHdr() with { Haze = Noon });
        Assert.Equal(0f, haze.X);
        Assert.Equal(1f / 2608f, haze.Y, 6);
        Assert.Equal(0.76f, haze.Z, 3);
        Assert.Equal(1f, haze.W, 3);
        Assert.Equal(0.185f, near.W, 3);
        static float Luminance(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;
        // Far haze darker than the game's sky, near haze about as bright (by day).
        Assert.InRange(Luminance(far), 0.5f, 0.85f);
        Assert.InRange(Luminance(near), 0.95f, 1.35f);
    }

    [Fact]
    public void A_dark_game_sky_gives_way_to_the_scene_fog()
    {
        var night = Noon with { Sky = new Vector3(0.004f, 0.007f, 0.009f) };
        var (haze, _, _) = GameHaze.Constants(SceneLighting.ForHour(1f, 4000f) with { Haze = night });
        Assert.InRange(haze.W, 0f, 0.01f);
        Assert.True(haze.W > 0f);
    }
}
