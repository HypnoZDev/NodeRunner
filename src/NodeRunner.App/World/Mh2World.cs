using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Manhunt2;
using NodeRunner.Data.Textures;
using NodeRunner.Data.Water;

namespace NodeRunner.App.World;

// The Manhunt 2 installation opened in this session: its files, listed on a worker thread, and the one level shown
// (each level is a world of its own, built when chosen).
internal sealed class Mh2World : IOtherWorld
{
    private volatile bool _busy;
    private volatile string _status = "";
    private volatile string? _error;
    private volatile Shown? _shown;
    private volatile string? _opening;
    private volatile string? _levelError;
    private volatile bool _startPending;

    // The level shown and its readers, swapped together once a new level is ready.
    private sealed record Shown(Mh2Level Level, Mh2ModelReader Reader, Mh2ModelReader Viewer);

    public Mh2FileSystem Files { get; private set; } = new();

    public string? Folder { get; private set; }

    public bool IsBusy => _busy;

    public string Status => _status;

    public string? Error => _error;

    public bool IsLoaded => !_busy && Folder is not null && _error is null;

    // The level shown: the previous one stays while another is read, and when that one fails.
    public Mh2Level? Level => _shown?.Level;

    // The level being read, null otherwise.
    public string? Opening => _opening;

    public MapLibrary? Library => Level?.Library;

    public ModelCatalog? Models => Level?.Models;

    public TextureCatalog? Textures => Level?.Textures;

    public HashNames? Names => Level?.Names;

    public IModelReader ModelReader => (IModelReader?)_shown?.Reader ?? NoModels.Instance;

    // Every version of each model (lights on and off...), listed in the Viewer's Parts tab.
    public IModelReader ViewerModelReader => (IModelReader?)_shown?.Viewer ?? NoModels.Instance;

    public ITextureReader TextureReader { get; private set; } = new NoTextures();

    public WaterMap? Water => null;

    public string GameName => "Manhunt 2";

    public string MapFileKind => "INST";

    // Opens the game, then the level asked for (the first one when it is not in the game).
    public void Load(string folder, string? level = null)
    {
        if (_busy)
            return;
        _busy = true;
        _error = null;
        _shown = null;
        _opening = level;
        Folder = folder;
        var files = Files = new Mh2FileSystem();
        TextureReader = new Mh2TextureReader(files);
        Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _status = L("Lecture des fichiers de Manhunt 2...");
                files.Open(folder);
                if (files.Levels.Count == 0)
                    throw new InvalidDataException(L("Aucun niveau trouvé dans le dossier de Manhunt 2."));
                Build(files, level is not null && files.Levels.Contains(level, StringComparer.OrdinalIgnoreCase) ? level : files.Levels[0], clock);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _error = ex.Message;
            }
            finally
            {
                _opening = null;
                _busy = false;
            }
        });
    }

    // Shows another level; the camera goes to where the player starts it.
    public void OpenLevel(string level)
    {
        if (_busy || Folder is null || !Files.Levels.Contains(level, StringComparer.OrdinalIgnoreCase))
            return;
        _busy = true;
        _levelError = null;
        _opening = level;
        var files = Files;
        Task.Run(() =>
        {
            try
            {
                Build(files, level, System.Diagnostics.Stopwatch.StartNew());
                _startPending = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Diagnostics.ErrorLog.Add(GameName, $"{level} : {ex.Message}");
                _levelError = L($"Le niveau {level} n'a pas pu être lu : {ex.Message}");
            }
            finally
            {
                _opening = null;
                _busy = false;
            }
        });
    }

    // Why the last level asked for could not be shown (the previous one still is); given once.
    public string? TakeLevelError()
    {
        if (_busy)
            return null;
        string? error = _levelError;
        _levelError = null;
        return error;
    }

    // Asks for the camera to go to where the player starts the level shown (first session of the game).
    public void GoToStart() => _startPending = true;

    // Where the player starts the level shown, once the level is ready; given once.
    public (System.Numerics.Vector3 Position, System.Numerics.Quaternion Rotation)? TakeStart()
    {
        if (!_startPending || _busy || Level is not { } level)
            return null;
        _startPending = false;
        return level.PlayerStart;
    }

    private void Build(Mh2FileSystem files, string level, System.Diagnostics.Stopwatch clock)
    {
        _status = L($"Lecture du niveau {level}...");
        // A new reader for each level: it keeps the models it read, those of the previous level are let go.
        var reader = new Mh2ModelReader(files) { OnlyShownVersion = true };
        var built = Mh2Level.Build(files, level, reader);
        foreach (string error in built.Errors)
            Diagnostics.ErrorLog.Add(GameName, error);
        _shown = new Shown(built, reader, new Mh2ModelReader(files) { Translucent = reader.Translucent });
        _status = L($"{level} : {built.ObjectCount} objets, lu en {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    private sealed class NoModels : IModelReader
    {
        public static readonly NoModels Instance = new();

        public IReadOnlyDictionary<uint, ModelData> ReadModels(string path) => new Dictionary<uint, ModelData>();
    }

    private sealed class NoTextures : ITextureReader
    {
        public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path) => new Dictionary<uint, TextureData>();
    }
}
