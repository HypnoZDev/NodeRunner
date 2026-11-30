using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Manhunt2;
using NodeRunner.Data.Textures;
using NodeRunner.Data.Water;

namespace NodeRunner.App.World;

// The Manhunt 2 installation opened in this session: its files, listed on a worker thread. Its models and level scenery
// can be read; the levels are not drawn yet: the 3D view stays empty.
internal sealed class Mh2World : IOtherWorld
{
    private volatile bool _busy;
    private volatile string _status = "";
    private volatile string? _error;

    public Mh2FileSystem Files { get; private set; } = new();

    public string? Folder { get; private set; }

    public bool IsBusy => _busy;

    public string Status => _status;

    public string? Error => _error;

    public bool IsLoaded => !_busy && Folder is not null && _error is null;

    public MapLibrary? Library { get; private set; }

    public ModelCatalog? Models { get; private set; }

    public TextureCatalog? Textures { get; private set; }

    public HashNames? Names { get; private set; }

    public IModelReader ModelReader { get; private set; } = new NoModels();

    public ITextureReader TextureReader { get; private set; } = new NoTextures();

    public WaterMap? Water => null;

    public string GameName => "Manhunt 2";

    public string MapFileKind => "INST";

    public void Load(string folder)
    {
        if (_busy)
            return;
        _busy = true;
        _error = null;
        Folder = folder;
        var files = Files = new Mh2FileSystem();
        TextureReader = new Mh2TextureReader(files);
        ModelReader = new Mh2ModelReader(files);
        Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _status = L("Lecture des fichiers de Manhunt 2...");
                files.Open(folder);
                Library = MapLibrary.FromMaps([], []);
                Models = ModelCatalog.FromIndex(new Dictionary<uint, string>(), new Dictionary<uint, string>(), new Dictionary<uint, string>());
                Textures = new TextureCatalog(new Dictionary<uint, string>(), new Dictionary<uint, uint>());
                Names = new HashNames();
                _status = L($"{files.Levels.Count} niveaux trouvés en {clock.Elapsed.TotalSeconds:0.0} s.");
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

    private sealed class NoModels : IModelReader
    {
        public IReadOnlyDictionary<uint, ModelData> ReadModels(string path) => new Dictionary<uint, ModelData>();
    }

    private sealed class NoTextures : ITextureReader
    {
        public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path) => new Dictionary<uint, TextureData>();
    }
}
