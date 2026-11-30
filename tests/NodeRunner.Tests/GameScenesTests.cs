using NodeRunner.App.Configuration;
using NodeRunner.Render;

namespace NodeRunner.Tests;

// The hour and weather chosen in another game never change GTA V's.
public class GameScenesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-scenes-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Another_game_keeps_its_own_hour_and_weather()
    {
        var settings = new AppSettings { TimeOfDay = 13f, Weather = Weather.Clouds };

        // A game never set starts from the shared values of older settings.
        Assert.Equal(13f, settings.TimeOfDayIn(GameKind.RedDead));
        Assert.Equal(Weather.Clouds, settings.WeatherIn(GameKind.Manhunt2));

        settings.SetTimeOfDay(GameKind.RedDead, 18.9f);
        settings.SetWeather(GameKind.RedDead, Weather.Rain);

        Assert.Equal(13f, settings.TimeOfDay);
        Assert.Equal(Weather.Clouds, settings.Weather);
        Assert.Equal(18.9f, settings.TimeOfDayIn(GameKind.RedDead));
        Assert.Equal(Weather.Rain, settings.WeatherIn(GameKind.RedDead));
        Assert.Equal(13f, settings.TimeOfDayIn(GameKind.Manhunt2));

        settings.SetTimeOfDay(GameKind.Gta5, 7f);
        Assert.Equal(7f, settings.TimeOfDay);
        Assert.Equal(18.9f, settings.TimeOfDayIn(GameKind.RedDead));
    }

    [Fact]
    public void Each_game_hour_survives_a_restart()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        var settings = new AppSettings();
        settings.SetTimeOfDay(GameKind.RedDead, 19f);
        settings.SetWeather(GameKind.RedDead, Weather.Thunder);
        settings.Save(path);

        var read = AppSettings.Load(path);

        Assert.Equal(19f, read.TimeOfDayIn(GameKind.RedDead));
        Assert.Equal(Weather.Thunder, read.WeatherIn(GameKind.RedDead));
        Assert.Equal(new AppSettings().TimeOfDay, read.TimeOfDay);
    }

    [Fact]
    public void The_hour_set_in_a_Red_Dead_session_is_not_GTA_V_hour()
    {
        var state = new NodeRunner.App.AppState(new AppPaths(_root, Path.Combine(_root, "data"), false), new AppSettings { TimeOfDay = 13f })
        {
            ActiveGame = GameKind.RedDead,
        };

        state.TimeOfDay = 20f;

        Assert.Equal(13f, state.Settings.TimeOfDay);
        Assert.Equal(20f, state.TimeOfDay);
    }
}
