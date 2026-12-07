using NodeRunner.Data.Audio;
using NodeRunner.Data.Collisions;
using NodeRunner.Data.Native.Audio;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Installation;
using NodeRunner.Data.Native.Archives;
using NodeRunner.Data.Native.Paths;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.Collisions;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Native.Models;
using NodeRunner.Data.Native.NavMeshes;
using NodeRunner.Data.Native.Dlc;
using NodeRunner.Data.Native.Scenarios;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Data.Native.Textures;
using NodeRunner.Data.Paths;
using NodeRunner.Data.Scenarios;
using NodeRunner.Data.Textures;
using NodeRunner.Data.Trains;
using NodeRunner.Data.Water;

namespace NodeRunner.App.World;

// Opens the game archives and reads the map data on a background thread, so the window stays responsive.
internal sealed class WorldLoader : IDisposable
{
    private readonly object _lock = new();
    private int _generation;
    private RpfFileSystem? _files;
    // The published archives; each load running on them holds them too.
    private ArchiveLease? _lease;
    // Cancels the running load when another one starts or the loader closes.
    private CancellationTokenSource? _cancel;

    // Tests: the archive keys, and a call at each step of a load (generation, step) from its thread: each progress
    // message, and MapsStep when the map objects start.
    internal Func<IArchiveKeySource> KeySource { get; init; } = () => new GameArchiveKeys();
    internal Action<int, string>? StepReached { get; init; }

    internal const string MapsStep = "maps";

    // The generation whose maps were published last.
    internal int PublishedGeneration { get; private set; }

    public GameInstallation? Game { get; private set; }

    public bool IsBusy { get; private set; }

    public string Status { get; private set; } = L("Aucune donnée chargée.");

    public string? Error { get; private set; }

    // Key loading of the last opening of the archives (what was tried, what worked), for error reports.
    public GameArchiveKeys? Keys { get; private set; }

    public PathNetwork? PathNetwork { get; private set; }

    public ScenarioSet? Scenarios { get; private set; }

    public NavMeshCatalog? NavMeshes { get; private set; }

    public WaterMap? Water { get; private set; }

    public MapLibrary? Maps { get; private set; }

    public CollisionCatalog? Collisions { get; private set; }

    // The project's own files and the prop library's, seen as game files (null without any).
    public LooseFileOverlay? ProjectFiles { get; private set; }

    // Folder of the prop library shared by every project, read with the map.
    public string? LibraryFolder { get => _libraryFolder; set => _libraryFolder = value; }

    private volatile string? _libraryFolder;

    public ModelCatalog? Models { get; private set; }

    public IModelReader? ModelReader { get; private set; }

    // The files the models are read from: the game with the project's and the library's files over it.
    public IGameFileSystem? ModelFiles { get; private set; }

    public TextureCatalog? Textures { get; private set; }

    public ITextureReader? TextureReader { get; private set; }

    public HashNames? Names { get; private set; }

    // Vehicle model sets (popGroup of the parking spots).
    public ModelSets VehicleSets { get; private set; } = ModelSets.Empty;

    public ModelSets PedSets { get; private set; } = ModelSets.Empty;

    // Text file of names written by the user (one per line), added to those found in the game files; read with the
    // map.
    public string? UserNamesFile { get; init; }

    public (int Count, string? Error) UserNames { get; private set; }

    public GameContent? Content { get; private set; }

    // Data read in the background the first time it is asked for: a failure goes to the error log (once) instead of
    // leaving the data "being read" for ever without a word.
    private static Task<T> ReadWhenAsked<T>(string what, Func<T> read) => Task.Run(() =>
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Diagnostics.ErrorLog.Add(what, ex);
            throw;
        }
    });

    private static string? ErrorOf(Task? reading) => reading is { IsFaulted: true } ? reading.Exception!.GetBaseException().Message : null;

    // Vehicle palette, colours and sheets: read in the background the first time they are asked for (model viewer),
    // null until then.
    public VehicleData? Vehicles
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_vehicleDataContent != content)
            {
                _vehicleDataContent = content;
                _vehicleData = ReadWhenAsked(L("Véhicules"), () => VehicleData.Load(content));
            }
            return _vehicleData is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    private GameContent? _vehicleDataContent;
    private Task<VehicleData>? _vehicleData;

    // Train tracks (traintracks.xml and the .dat of each track): read in the background the first time they are asked for.
    public TrainTrackSet? TrainTracks
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_trainTracksContent != content)
            {
                _trainTracksContent = content;
                _trainTracks = ReadWhenAsked(L("Voies ferrées"), () =>
                {
                    var set = TrainTrackSet.Load(content.ReadFile);
                    foreach (var error in set.Errors)
                        Diagnostics.ErrorLog.Add(L("Voies ferrées"), error);
                    return set;
                });
            }
            return _trainTracks is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    public string? TrainTracksError => ErrorOf(_trainTracks);

    private GameContent? _trainTracksContent;
    private Task<TrainTrackSet>? _trainTracks;

    // Door tunings (doortuning.ymt): read in the background the first time a door is selected, null until then.
    public DoorTunings? DoorTunings
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_doorTuningContent != content)
            {
                _doorTuningContent = content;
                _doorTunings = Task.Run(() =>
                {
                    try
                    {
                        var tunings = DoorTunings.Load(content, new DoorTuningReader());
                        foreach (var error in tunings.Errors)
                            Diagnostics.ErrorLog.Add(L("Réglages des portes"), error);
                        return tunings;
                    }
                    catch (Exception ex)
                    {
                        // Any error: the doors are shown without their tuning.
                        Diagnostics.ErrorLog.Add(L("Réglages des portes"), ex);
                        return Data.Maps.DoorTunings.Empty;
                    }
                });
            }
            return _doorTunings is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    private GameContent? _doorTuningContent;
    private Task<DoorTunings>? _doorTunings;

    // Audio occlusion files of the interiors: listed in the background the first time an interior is selected, each
    // file read when asked for; null until listed.
    public AudioOcclusionCatalog? AudioOcclusion
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_audioOcclusionContent != content)
            {
                _audioOcclusionContent = content;
                _audioOcclusion = ReadWhenAsked(L("Occlusion audio"), () => AudioOcclusionCatalog.Load(content, new AudioOcclusionReader()));
            }
            return _audioOcclusion is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    // Why the listing failed, null while it is being made or once it is there.
    public string? AudioOcclusionError => ErrorOf(_audioOcclusion);

    // The same, waiting for the listing (export).
    public AudioOcclusionCatalog? WaitAudioOcclusion()
    {
        _ = AudioOcclusion;
        try
        {
            return _audioOcclusion?.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null; // Already in the error log.
        }
    }

    private GameContent? _audioOcclusionContent;
    private Task<AudioOcclusionCatalog>? _audioOcclusion;

    // Audio settings of the interiors and rooms (.dat151.rel): read in the background the first time they are asked for.
    public AudioGameData? AudioGameData
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_audioGameDataContent != content)
            {
                _audioGameDataContent = content;
                _audioGameData = ReadWhenAsked(L("Données audio"), () =>
                {
                    var data = Data.Audio.AudioGameData.Load(content, new GameDataReader());
                    foreach (var error in data.Errors)
                        Diagnostics.ErrorLog.Add(L("Données audio"), error);
                    return data;
                });
            }
            return _audioGameData is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    public string? AudioGameDataError => ErrorOf(_audioGameData);

    // The same, waiting for the reading (export).
    public AudioGameData? WaitAudioGameData()
    {
        _ = AudioGameData;
        try
        {
            return _audioGameData?.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null; // Already in the error log.
        }
    }

    private GameContent? _audioGameDataContent;
    private Task<AudioGameData>? _audioGameData;

    // Every sound of the game (.dat54.rel) and where its banks are: read in the background the first time it is asked for.
    public SoundTree? SoundTree
    {
        get
        {
            if (Content is not { } content)
                return null;
            if (_soundTreeContent != content)
            {
                _soundTreeContent = content;
                _soundTree = ReadWhenAsked(L("Sons du jeu"), () =>
                {
                    var bankReader = new SoundBankReader(_files?.AudioKey);
                    var tree = Data.Audio.SoundTree.Load(content, new SoundTreeReader(), path =>
                        content.ReadFile(path) is { } bank ? bankReader.Read(bank).Tracks.Select(t => t.Id) : []);
                    foreach (var error in tree.Errors)
                        Diagnostics.ErrorLog.Add(L("Sons du jeu"), error);
                    return tree;
                });
            }
            return _soundTree is { IsCompletedSuccessfully: true } done ? done.Result : null;
        }
    }

    public string? SoundTreeError => ErrorOf(_soundTree);

    private GameContent? _soundTreeContent;
    private Task<SoundTree>? _soundTree;

    public RpfFileSystem? Files => _files;

    // What drawing the models needs, read together: a load publishes these one after the other, and a reader taken
    // in between would keep a map without its model or texture reader.
    public (MapLibrary? Maps, ModelCatalog? Models, IModelReader? ModelReader, TextureCatalog? Textures, ITextureReader? TextureReader) ModelSources()
    {
        lock (_lock)
            return (Maps, Models, ModelReader, Textures, TextureReader);
    }

    public MapSelection Selection { get; private set; }

    private HashSet<string>? _hiddenScriptedMaps;

    public TimeSpan LoadDuration { get; private set; }

    // Starts loading game with this map selection (or clears everything if null).
    public void Load(GameInstallation? game, MapSelection selection, IReadOnlySet<string>? hiddenScriptedMaps, string? saveFolder,
        IReadOnlyList<string>? extraFolders = null)
    {
        _saveFolder = saveFolder;
        _extraFolders = extraFolders ?? [];
        bool sameGame = SameGame(game, Game);
        bool sameHidden = hiddenScriptedMaps is null
            ? _hiddenScriptedMaps is null
            : _hiddenScriptedMaps is not null && _hiddenScriptedMaps.SetEquals(hiddenScriptedMaps);
        if (sameGame && selection == Selection && sameHidden && !_reloadRequested)
            return;
        _reloadRequested = false;
        var hidden = hiddenScriptedMaps?.ToHashSet();

        LoadContext context;
        ArchiveLease? openFiles;
        PathNetwork? paths;
        ScenarioSet? scenarios;
        lock (_lock)
        {
            int generation = ++_generation;
            _cancel?.Cancel();
            _cancel = new CancellationTokenSource();
            context = new LoadContext(generation, _cancel.Token, saveFolder, extraFolders ?? [], _libraryFolder,
                OccluderFileNames, hidden, System.Diagnostics.Stopwatch.StartNew());
            Selection = selection;
            _hiddenScriptedMaps = hidden;
            Content = null;
            Maps = null;
            Collisions = null;
            Models = null;
            ModelReader = null;
            ModelFiles = null;
            Textures = null;
            TextureReader = null;
            Names = null;
            Error = null;

            // The base data is complete once the navmesh index is published.
            openFiles = sameGame && NavMeshes is not null && _lease is { } lease && lease.TryAcquire() ? lease : null;
            paths = PathNetwork;
            scenarios = Scenarios;
            if (openFiles is null)
            {
                Game = game;
                PathNetwork = null;
                Scenarios = null;
                NavMeshes = null;
                Water = null;
                // Closed once the loads still reading them have stopped.
                _lease?.Release();
                _lease = null;
                _files = null;
            }
        }

        if (game is null)
        {
            IsBusy = false;
            Status = L("Aucune donnée chargée.");
            return;
        }

        IsBusy = true;
        if (openFiles is not null)
        {
            Status = L("Changement de version de la carte...");
            Task.Run(() => LoadMaps(openFiles, selection, context, paths, scenarios));
        }
        else
        {
            Status = L("Ouverture des archives du jeu...");
            Task.Run(() => LoadInBackground(game, selection, context));
        }
    }

    // What one load reads, taken when it starts: a later change (another project opened...) belongs to the next load.
    private sealed record LoadContext(int Generation, CancellationToken Cancel, string? SaveFolder, IReadOnlyList<string> ExtraFolders,
        string? LibraryFolder, IReadOnlySet<string> OccluderFileNames, HashSet<string>? HiddenScriptedMaps,
        System.Diagnostics.Stopwatch Clock);

    // Archives shared by the loaded world and the loads reading them: closed when the last of them lets go.
    private sealed class ArchiveLease(RpfFileSystem files)
    {
        private int _users = 1;

        public RpfFileSystem Files { get; } = files;

        public bool TryAcquire()
        {
            lock (this)
            {
                if (_users == 0)
                    return false;
                _users++;
                return true;
            }
        }

        public void Release()
        {
            bool last;
            lock (this)
                last = --_users == 0;
            if (last)
                Files.Dispose();
        }
    }

    private (int Count, string? Error) ReadUserNames(HashNames names)
    {
        if (UserNamesFile is not { } path || !File.Exists(path))
            return (0, null);
        try
        {
            return (names.AddLines(File.ReadLines(path)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, ex.Message);
        }
    }

    private void LoadInBackground(GameInstallation game, MapSelection selection, LoadContext context)
    {
        int generation = context.Generation;
        var progress = new Progress(this, context);
        var keySource = KeySource();
        Keys = keySource as GameArchiveKeys;
        var files = new RpfFileSystem(keySource);
        ArchiveLease? lease = null;
        bool handedOver = false;
        PathNetwork network;
        ScenarioSet scenarios;
        try
        {
            files.Open(game, progress);
            context.Cancel.ThrowIfCancellationRequested();

            // Held by the world once published, and by this load until it ends.
            if (!Publish(generation, () =>
                {
                    lease = new ArchiveLease(files);
                    lease.TryAcquire();
                    _lease = lease;
                    _files = files;
                }))
            {
                files.Dispose();
                return; // Another installation was selected meanwhile.
            }

            progress.Report(L("Lecture des pathnodes..."));
            network = PathNetwork.Load(files, new YndReader(), progress);
            if (!Publish(generation, () => PathNetwork = network))
                return;

            progress.Report(L("Lecture des scénarios..."));
            scenarios = ScenarioSet.Load(files, new ScenarioRegionReader(), progress);
            if (!Publish(generation, () => Scenarios = scenarios))
                return;

            progress.Report(L("Lecture de l'eau..."));
            var water = WaterMap.Load(files);
            WaterLookReader.Load(files, water);
            if (!Publish(generation, () => Water = water))
                return;

            progress.Report(L("Index des navmesh..."));
            var navMeshes = NavMeshCatalog.Create(files, new YnvReader());
            if (!Publish(generation, () => NavMeshes = navMeshes))
                return;
            handedOver = true;
        }
        catch (Exception ex)
        {
            if (lease is null)
                files.Dispose();
            Fail(context, ex);
            return;
        }
        finally
        {
            if (!handedOver)
                lease?.Release();
        }

        // The lease passes to LoadMaps, which lets it go.
        LoadMaps(lease!, selection, context, network, scenarios);
    }

    // Reads the DLC configuration, then the map objects, models and textures of this selection.
    private volatile string? _saveFolder;

    // The open project's stream folder, null without a project.
    public string? SaveFolder => _saveFolder;

    // Stream folders of the other projects shown with the open one.
    private volatile IReadOnlyList<string> _extraFolders = [];

    // Maps loaded from another project's stream folder, by file name: that folder (where they are saved again).
    public IReadOnlyDictionary<string, string> ExtraMapFolders { get; private set; } = new Dictionary<string, string>();

    private bool _reloadRequested;

    public void RequestMapReload() => _reloadRequested = true;

    public bool ReloadPending => _reloadRequested;

    // Occluder map files of the save folder: rebuilt from the project's occlusion changes, not map files to load.
    public IReadOnlySet<string> OccluderFileNames { get; set; } = new HashSet<string>();

    // The .ymap files of the save folder, uncompressed, by file name; unreadable ones are reported in errors.
    private static Dictionary<string, byte[]> ReadSavedMaps(string? folder, IReadOnlySet<string> skipped, List<string> errors)
    {
        var maps = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (folder is null || !Directory.Exists(folder))
            return maps;
        foreach (var file in Directory.EnumerateFiles(folder, "*.ymap"))
        {
            if (skipped.Contains(Path.GetFileName(file)))
                continue;
            try
            {
                maps[Path.GetFileName(file)] = ResourceFile.Read(File.ReadAllBytes(file)).Content;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetFileName(file)} : {ex.Message}");
            }
        }
        return maps;
    }

    // Occluder map files of another project's stream folder: rebuilt by that project, not shown here.
    private static IReadOnlySet<string> ExtraOccluderFileNames(string streamFolder)
    {
        try
        {
            return OccluderEdits.Load(Path.GetDirectoryName(Path.GetFullPath(streamFolder))).StreamFileNames
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return new HashSet<string>();
        }
    }

    // The project folder's name of a stream folder.
    private static string ProjectName(string? streamFolder) =>
        streamFolder is null ? "" : Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(streamFolder))) ?? "";

    // The game's .ybn files that the project changed and wrote into its stream folder: not the project's own files.
    private static HashSet<string> GameCollisionFiles(string? streamFolder)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (streamFolder is null || Path.GetDirectoryName(Path.GetFullPath(streamFolder)) is not { } project)
            return names;
        string file = Path.Combine(project, CollisionEdits.FileName);
        try
        {
            if (File.Exists(file))
            {
                foreach (var path in CollisionEdits.FromJson(File.ReadAllText(file)).Files.Keys)
                {
                    if (!path.StartsWith(GameContent.LooseFilesRoot + "\\", StringComparison.OrdinalIgnoreCase))
                        names.Add(Path.GetFileName(path));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            // Reported when the project loads its changes.
        }
        return names;
    }

    // lease: held for this load, let go when it ends. basePaths, baseScenarios: the game's, read with the archives.
    private void LoadMaps(ArchiveLease lease, MapSelection selection, LoadContext context, PathNetwork? basePaths, ScenarioSet? baseScenarios)
    {
        int generation = context.Generation;
        var files = lease.Files;
        var hiddenScriptedMaps = context.HiddenScriptedMaps;
        var clock = context.Clock;
        string? saveFolder = context.SaveFolder;
        var progress = new Progress(this, context);
        try
        {
            progress.Step(MapsStep);
            progress.Report(L("Lecture des packs DLC..."));
            // The project's own types, models and textures (a mapping with custom buildings) and the library's count as
            // game files.
            var extras = context.ExtraFolders;
            var source = LooseFileOverlay.Over(files, saveFolder, GameCollisionFiles(saveFolder), context.LibraryFolder, extras);
            var content = GameContent.Load(source, new DlcManifestReader(), selection);
            if (!Publish(generation, () => Content = content))
                return;
            // The navmesh tiles the DLC packs of this map version replace.
            var navMeshes = NavMeshCatalog.Create(source, new YnvReader(), content.EnumerateFiles(".ynv"));
            if (!Publish(generation, () => NavMeshes = navMeshes))
                return;

            progress.Report(L("Lecture des objets de la carte..."));
            var savedErrors = new List<string>();
            var saved = ReadSavedMaps(saveFolder, context.OccluderFileNames, savedErrors);
            var extraMaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var extra in extras)
            {
                foreach (var (name, bytes) in ReadSavedMaps(extra, ExtraOccluderFileNames(extra), savedErrors))
                {
                    if (saved.TryAdd(name, bytes))
                        extraMaps[name] = extra;
                    else
                        savedErrors.Add(L($"{name} : présent dans plusieurs projets ouverts, version de « {ProjectName(extraMaps.GetValueOrDefault(name) ?? saveFolder)} » affichée"));
                }
            }
            var maps = MapLibrary.Load(content, new YtypReader(), new YmapReader(), progress, hiddenScriptedMaps, saved);
            maps.SavedMapErrors.AddRange(savedErrors);
            context.Cancel.ThrowIfCancellationRequested();

            progress.Report(L("Index des modèles 3D..."));
            var models = ModelCatalog.Create(content);

            progress.Report(L("Index des textures..."));
            var textures = TextureCatalog.Create(content, new GtxdReader());
            var names = HashNames.FromFileNames(content, maps.GetArchetypeHashes());
            var modelSets = ModelSets.Empty;
            var pedSets = ModelSets.Empty;
            try
            {
                modelSets = ModelSets.LoadVehicles(files);
            }
            catch (InvalidDataException ex)
            {
                Diagnostics.ErrorLog.Add(L("Véhicules garés"), ex);
            }
            try
            {
                pedSets = ModelSets.LoadPeds(files);
            }
            catch (InvalidDataException ex)
            {
                Diagnostics.ErrorLog.Add(L("Scénarios"), ex);
            }
            foreach (var name in modelSets.AllNames.Concat(pedSets.AllNames))
                names.Add(name);
            try
            {
                foreach (var name in TimecycleNames.Read(files))
                    names.Add(name);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Diagnostics.ErrorLog.Add(L("Zones de timecycle"), ex);
            }
            var userNames = ReadUserNames(names);
            context.Cancel.ThrowIfCancellationRequested();

            progress.Report(L("Index des collisions..."));
            var collisions = CollisionCatalog.Create(content, new YbnReader(source), new MapCacheReader(),
                maps.GetInteriorArchetypeHashes());

            // Road nodes: the game's, with the project's saved files put back (unsaved moves are dropped, like the maps').
            var pathErrors = new List<string>();
            var paths = basePaths?.WithSavedAreas(files, new YndReader(), PathFileSaver.ReadSaved(saveFolder, pathErrors), pathErrors);
            maps.SavedMapErrors.AddRange(pathErrors);
            var scenarioErrors = new List<string>();
            var scenarios = baseScenarios is { } loadedScenarios
                ? loadedScenarios.WithSavedRegions(files, new ScenarioRegionReader(),
                    ScenarioFileSaver.ReadSaved(saveFolder, loadedScenarios.Regions.Select(r => r.Name).ToList(), scenarioErrors), scenarioErrors)
                : null;
            maps.SavedMapErrors.AddRange(scenarioErrors);
            progress.Report(L("Fin du chargement..."));

            lock (_lock)
            {
                if (generation != _generation)
                    return;
                Maps = maps;
                ExtraMapFolders = extraMaps;
                if (paths is not null)
                    PathNetwork = paths;
                if (scenarios is not null)
                    Scenarios = scenarios;
                Collisions = collisions;
                ProjectFiles = source as LooseFileOverlay;
                Models = models;
                ModelReader = new DrawableReader(source);
                ModelFiles = source;
                Textures = textures;
                TextureReader = new YtdReader(source);
                Names = names;
                VehicleSets = modelSets;
                PedSets = pedSets;
                UserNames = userNames;
                PublishedGeneration = generation;
                LoadDuration = clock.Elapsed;
                IsBusy = false;
                Status = L($"Chargé en {clock.Elapsed.TotalSeconds:0.0} s.");
            }
        }
        catch (Exception ex)
        {
            Fail(context, ex);
        }
        finally
        {
            lease.Release();
        }
    }

    private void Fail(LoadContext context, Exception ex)
    {
        lock (_lock)
        {
            // A cancelled load (replaced by another one, or the loader closed) has nothing to report.
            if (context.Generation != _generation || context.Cancel.IsCancellationRequested)
                return;
            Error = ex.Message;
            IsBusy = false;
            Diagnostics.ErrorLog.Add(L("Chargement de la carte"), ex);
            Status = L($"Échec du chargement : {ex.Message}");
        }
    }

    private bool Publish(int generation, Action apply)
    {
        lock (_lock)
        {
            if (generation != _generation)
                return false;
            apply();
            return true;
        }
    }

    private static bool SameGame(GameInstallation? a, GameInstallation? b) =>
        a is null ? b is null : b is not null && string.Equals(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        lock (_lock)
        {
            _generation++;
            _cancel?.Cancel();
            // Closed now, or when the running load stops.
            _lease?.Release();
            _lease = null;
            _files = null;
        }
    }

    // Forwards progress messages, ignoring those of an outdated load; each one is also a point where a cancelled load stops.
    private sealed class Progress(WorldLoader owner, LoadContext context) : IProgress<string>
    {
        public void Report(string value)
        {
            if (context.Generation == owner._generation)
                owner.Status = value;
            Step(value);
        }

        public void Step(string step)
        {
            owner.StepReached?.Invoke(context.Generation, step);
            context.Cancel.ThrowIfCancellationRequested();
        }
    }
}
