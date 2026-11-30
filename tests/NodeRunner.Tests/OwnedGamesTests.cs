using NodeRunner.App.Configuration;

namespace NodeRunner.Tests;

// Choosing a game folder, the owned games list and its migration keep GTA V available.
public class OwnedGamesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-owned-" + Guid.NewGuid().ToString("N"));
    private readonly string _gta5;

    public OwnedGamesTests()
    {
        _gta5 = Path.Combine(_root, "GTAV");
        Directory.CreateDirectory(_gta5);
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        File.WriteAllText(Path.Combine(_gta5, "GTA5.exe"), "");
    }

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

    private NodeRunner.App.AppState State(AppSettings settings) =>
        new(new AppPaths(_root, Path.Combine(_root, "data"), false), settings);

    [Fact]
    public void Choosing_the_GTA_V_folder_makes_it_owned_and_selected()
    {
        var state = State(new AppSettings { OwnedGames = [] });
        state.RedetectGame();
        Assert.Null(state.Game);

        Assert.True(state.TrySetGameFolder(OwnedGame.Gta5, _gta5));

        Assert.Contains(OwnedGame.Gta5, state.Settings.OwnedGames!);
        Assert.Equal(Path.GetFullPath(_gta5), state.Game?.FolderPath);
    }

    [Fact]
    public void Migration_keeps_a_GTA_V_whose_folder_is_missing_today()
    {
        var settings = new AppSettings { GameFolder = Path.Combine(_root, "unplugged", "GTAV"), LastGame = GameKind.Gta4 };
        var state = State(settings);

        Assert.Contains(OwnedGame.Gta5, state.KnownGames());
        Assert.Contains(OwnedGame.Gta4, state.KnownGames());
    }

    [Fact]
    public void Changing_another_game_leaves_the_GTA_V_selection_alone()
    {
        var state = State(new AppSettings { OwnedGames = [OwnedGame.Gta5, OwnedGame.RedDead] });
        Assert.True(state.TrySetGameFolder(OwnedGame.Gta5, _gta5));
        var game = state.Game;

        File.Delete(Path.Combine(_gta5, "GTA5.exe"));
        state.SetOwned(OwnedGame.RedDead, false);
        state.ForgetGameFolder(OwnedGame.Manhunt2);

        Assert.Same(game, state.Game);
    }
}
