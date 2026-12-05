using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Rdr;
using NodeRunner.Data.Textures;
using NodeRunner.Data.Water;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// The Red Dead Redemption installation opened in this session: archives, the index of its models (kept in a file) and
// its map, read on a worker thread.
internal sealed class RdrWorld : IOtherWorld, IDisposable
{
    private readonly string _cacheFolder;

    // Below this much memory, the smallest plants (two thirds of a million desert bushes) are left out.
    private const long SmallPlantsMemory = 8L << 30;

    private volatile bool _busy;
    private volatile string _status = "";
    private volatile string? _error;
    private volatile RdrScene? _scene;
    private volatile IReadOnlyDictionary<string, RdrSkyhat> _skyhats = new Dictionary<string, RdrSkyhat>();

    // The game's light of each weather through the day, by the weather's name in its files.
    private static readonly string[] SkyhatWeathers = ["clear", "fair", "cloudy", "rainy", "stormy", "snowy"];

    public RdrFileSystem Files { get; private set; } = new();

    public string? Folder { get; private set; }

    public bool IsBusy => _busy;

    public string Status => _status;

    public string? Error => _error;

    public bool IsLoaded => !_busy && Folder is not null && _error is null;

    public RdrScene? Scene => _scene;

    public MapLibrary? Library => _scene?.Library;

    public ModelCatalog? Models => _scene?.Models;

    public TextureCatalog? Textures => _scene?.Textures;

    public HashNames? Names => _scene?.Names;

    public IReadOnlyDictionary<uint, string>? TexturePool => _scene?.TexturePool;

    public IModelReader ModelReader { get; private set; }

    public ITextureReader TextureReader { get; private set; }

    // The rivers and lakes are parts of the models, drawn as water by the model layer.
    public WaterMap? Water => null;

    public string GameName => "Red Dead Redemption";

    public string MapFileKind => "WSI";

    // The small plants were left out for lack of memory.
    public bool SmallPlantsLeftOut { get; private set; }

    public RdrWorld(string cacheFolder)
    {
        _cacheFolder = cacheFolder;
        ModelReader = new RdrModelReader(Files);
        TextureReader = new RdrTextureReader(Files);
    }

    public void Load(string folder)
    {
        if (_busy)
            return;
        _busy = true;
        _error = null;
        _scene = null;
        _skyhats = new Dictionary<string, RdrSkyhat>();
        Folder = folder;
        var files = Files = new RdrFileSystem();
        ModelReader = new RdrModelReader(files);
        TextureReader = new RdrTextureReader(files);
        Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                files.Open(folder, new Progress(s => _status = s));
                foreach (string error in files.Errors)
                    Diagnostics.ErrorLog.Add(GameName, error);
                // A folder without the map's sectors would open on an empty world, with no word of why.
                if (!files.EnumerateFiles(".wsi").Any())
                    throw new InvalidDataException(L("Aucune carte trouvée dans ce dossier : ce n'est pas le dossier de Red Dead Redemption, ou ses archives sont incomplètes."));
                var index = LoadIndex(files);
                _status = L("Lecture de la carte");
                bool smallPlants = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= SmallPlantsMemory;
                SmallPlantsLeftOut = !smallPlants;
                var scene = RdrScene.Build(files, index, smallPlants);
                if (ModelReader is RdrModelReader reader)
                    reader.Recentered = scene.Recentered;
                _scene = scene;
                _skyhats = ReadSkyhats(files);
                _status = L($"Chargé en {clock.Elapsed.TotalSeconds:0.0} s.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _error = ex.Message;
            }
            finally
            {
                _busy = false;
            }
        });
    }

    // The light of a weather of the menu, as the game has it (null until the map is read, or without its file).
    public RdrSkyhat? Skyhat(Weather weather) => _skyhats.GetValueOrDefault(weather switch
    {
        Weather.ExtraSunny => "clear",
        Weather.Clear or Weather.Clearing or Weather.Smog => "fair",
        Weather.Clouds or Weather.Overcast or Weather.Foggy => "cloudy",
        Weather.Rain => "rainy",
        Weather.Thunder => "stormy",
        Weather.Snow => "snowy",
        _ => "clear",
    }) ?? _skyhats.GetValueOrDefault("clear");

    private static Dictionary<string, RdrSkyhat> ReadSkyhats(RdrFileSystem files)
    {
        var skyhats = new Dictionary<string, RdrSkyhat>();
        foreach (string weather in SkyhatWeathers)
        {
            string ending = $@"\tune\skyhat\kfskyhat_{weather}.xml";
            if (files.AllFiles.FirstOrDefault(p => p.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) is not { } path
                || files.ReadFile(path) is not { } bytes)
                continue;
            try
            {
                skyhats[weather] = RdrSkyhat.Read(new MemoryStream(bytes));
            }
            catch (System.Xml.XmlException ex)
            {
                Diagnostics.ErrorLog.Add("Red Dead Redemption", $"{path} : {ex.Message}");
            }
        }
        return skyhats;
    }

    // Read back from its file while the archives are unchanged; otherwise built again (a few seconds) and kept.
    private RdrIndex LoadIndex(RdrFileSystem files)
    {
        ulong stamp = RdrIndex.StampOf(files.Folder!, files.EnumerateArchives());
        string path = Path.Combine(_cacheFolder, "rdr-index.bin");
        try
        {
            if (File.Exists(path))
            {
                using var input = File.OpenRead(path);
                if (RdrIndex.Load(input, stamp) is { } kept)
                    return kept;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        var index = RdrIndex.Build(files, stamp, new Progress(s => _status = s));
        try
        {
            Directory.CreateDirectory(_cacheFolder);
            string temporary = path + ".tmp";
            using (var output = File.Create(temporary))
                index.Save(output);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.ErrorLog.Add(GameName, L($"Index des modèles non enregistré : {ex.Message}"));
        }
        return index;
    }

    public void Dispose() => Files.Dispose();

    // Reports on the worker thread itself (no synchronization context needed for a status text).
    private sealed class Progress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
