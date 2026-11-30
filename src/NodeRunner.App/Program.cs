using NodeRunner.App.Configuration;
using NodeRunner.App.Diagnostics;

namespace NodeRunner.App;

internal static class Program
{
    public static string Version =>
        typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public const string Name = "NodeRunner Studio";

    public const string Author = "Inside Rockstar";

    // "--game Gta4": opens that game at once, without the choice of the start-up screen (File > Change game).
    public const string GameArgument = "--game";

    private static AppState? _state;

    private static GameKind? RequestedGame(string[] args)
    {
        int at = Array.FindIndex(args, a => a.Equals(GameArgument, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length && Enum.TryParse<GameKind>(args[at + 1], ignoreCase: true, out var game) ? game : null;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // Errors escaping a window event or a thread: our own message and report instead of the raw .NET dialog.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                Crash(ex);
        };

        // Started by an update: the previous copy has closed before the installation is looked at.
        Updater.WaitForPrevious(args);
        var paths = AppPaths.Resolve();
        bool firstLaunch = !File.Exists(paths.SettingsFile);
        var loaded = AppSettings.Read(paths.SettingsFile);
        var settings = loaded.Settings;
        NodeRunner.Editor.Localization.Loc.Current = settings.InterfaceLanguage;
        if (Updater.Recover(Updater.AppFolder,
                ask: text => MessageBox.Show(text, Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes,
                tell: text => MessageBox.Show(text, Name, MessageBoxButtons.OK, MessageBoxIcon.Information)) == Updater.StartAction.Restart)
        {
            // The files of this version were put back: the previous version starts instead.
            try
            {
                Updater.Restart(Updater.AppFolder);
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                MessageBox.Show(L("Relance NodeRunner toi-même."), Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        }
        var state = new AppState(paths, settings) { KeepSettingsFile = !loaded.CanSave };
        _state = state;
        if (loaded.Message() is { } settingsProblem)
        {
            Diagnostics.ErrorLog.Add(L("Réglages"), settingsProblem, loaded.Error);
            state.Notify(settingsProblem, warning: true);
        }
        state.RedetectGame();
        if (settings.OwnedGames is null)
        {
            // First launch: the user says which games they own. Earlier versions: the games found so far are kept.
            if (firstLaunch)
            {
                using var owned = new OwnedGamesForm(state);
                owned.ShowDialog();
                state.SetOwnedGames(owned.Owned);
            }
            else
                state.SetOwnedGames(state.KnownGames());
        }
        state.SaveSettings(); // Creates settings.json on first launch so the user can find it.

        try
        {
            // The map starts loading at once, behind the start-up screen, then the 3D models around the camera (main
            // window still hidden): the main window opens on a loaded view.
            // With several games installed, the start-up screen asks which one to open (the last one by default). The
            // trilogy has one button, for the game of it opened last (the others are picked above the 3D view).
            var main = new MainForm(state);
            var games = new List<GameKind>();
            if (state.Game is not null)
                games.Add(GameKind.Gta5);
            if (state.Gta4Folder is not null)
                games.Add(GameKind.Gta4);
            var requested = RequestedGame(args);
            if (requested?.Classic() is { } requestedClassic && state.ClassicFolders.ContainsKey(requestedClassic))
                settings.LastClassicGame = requested.Value;
            if (state.ClassicFolders.Count > 0)
            {
                var classic = settings.LastClassicGame.Classic() is { } last && state.ClassicFolders.ContainsKey(last)
                    ? settings.LastClassicGame
                    : state.ClassicFolders.Keys.Order().First().Kind();
                games.Add(classic);
            }
            if (state.RdrFolder is not null)
                games.Add(GameKind.RedDead);
            if (state.Manhunt2Folder is not null)
                games.Add(GameKind.Manhunt2);
            if (games.Count > 0)
            {
                var game = games.Contains(settings.LastGame) ? settings.LastGame
                    : settings.LastGame.Classic() is not null && games.Any(g => g.Classic() is not null) ? games.First(g => g.Classic() is not null)
                    : games[0];
                bool started = false;
                void Start(GameKind chosen)
                {
                    started = true;
                    state.ActiveGame = chosen;
                    // Projects belong to GTA V: the last one is opened again only there.
                    if (chosen == GameKind.Gta4)
                    {
                        state.Gta4.Load(state.Gta4Folder!, settings.Gta4Episode);
                    }
                    else if (chosen == GameKind.RedDead)
                    {
                        state.Rdr.Load(state.RdrFolder!);
                    }
                    else if (chosen == GameKind.Manhunt2)
                    {
                        state.Manhunt2.Load(state.Manhunt2Folder!, settings.Manhunt2Level);
                    }
                    else if (chosen.Classic() is { } classicGame)
                    {
                        state.Classic.Load(state.ClassicFolders[classicGame], classicGame);
                        settings.LastClassicGame = chosen;
                    }
                    else
                    {
                        state.RestoreProject();
                        state.World.Load(state.Game, settings.MapSelection, settings.HiddenScriptedMaps, state.SaveFolder);
                    }
                    settings.LastGame = chosen;
                    state.SaveSettings();
                }
                bool direct = requested is { } chosenGame && games.Contains(chosenGame);
                if (direct)
                    game = requested!.Value;
                bool offer = games.Count > 1 && !direct;
                if (!offer)
                    Start(game);
                using var splash = new SplashForm(state.World, state.Gta4, state.Classic, state.Rdr, state.Manhunt2, games, main.PreloadModels, game, settings.Gta4Episode,
                    offer ? Start : null);
                Application.Run(splash);
                // Closed before a choice (Alt+F4): the highlighted game.
                if (!started)
                    Start(game);
            }
            else
            {
                state.RestoreProject();
            }
            Application.Run(main);
        }
        catch (Exception ex)
        {
            Crash(ex);
        }
    }

    private static int _crashing;

    private static void Crash(Exception ex)
    {
        if (Interlocked.Exchange(ref _crashing, 1) == 1)
            return;
        ErrorLog.Add(L("Plantage"), ex);
        string? report = ErrorReport.WriteCrashFile(_state, ex);
        string where = report is null ? "" : L($"\n\nUn rapport a été enregistré ici :\n{report}\n\nEnvoie ce fichier au développeur (Discord, GitHub) pour qu'il corrige le problème.");
        MessageBox.Show(L($"{Name} a rencontré une erreur et doit se fermer :\n\n{ex.Message}{where}"),
            Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
        if (report is not null)
        {
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{report}\"");
            }
            catch (Exception)
            {
                // Explorer not available: the path is in the message.
            }
        }
        Environment.Exit(1);
    }
}
