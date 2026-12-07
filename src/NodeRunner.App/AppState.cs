using NodeRunner.App.Configuration;
using NodeRunner.App.World;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Installation;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App;

// Application-wide state shared by the window and the UI.
internal sealed partial class AppState
{
    public AppPaths Paths { get; }
    // Keyboard shortcuts in use (Paramètres > Raccourcis).
    public Input.KeyMap Keys => _keys ??= new Input.KeyMap(Settings);
    private Input.KeyMap? _keys;

    // Paramètres > Raccourcis waiting for a key (set each frame while it waits): shortcuts and camera keys do nothing
    // then, nor on the frame after.
    public int KeyCaptureFrame { get; set; } = int.MinValue / 2;

    public bool IsCapturingKey => ImGuiNET.ImGui.GetFrameCount() - KeyCaptureFrame <= 1;

    public AppSettings Settings { get; }

    public GameInstallation? Game { get; private set; }

    public IReadOnlyList<GameInstallation> OtherInstallations { get; private set; } = [];

    public string AdapterName { get; set; } = "?";

    // Video memory of the models: used and limit (bytes), set by the main window.
    public Func<(long Used, long Limit)>? ModelMemoryInfo { get; set; }

    public (long Used, long Limit)? ModelMemory => ModelMemoryInfo?.Invoke();

    // Why the ray-traced reflections cannot be used on this PC (null: they can, or were not tried yet).
    public string? RayTracingProblem { get; set; }

    // Ray-traced reflections at work: models ready, models waiting, video memory taken (bytes); null when off.
    public Func<(int Ready, int Waiting, long Bytes)>? RayTracingInfo { get; set; }

    // The window shows the Windows 11 backdrop (Mica) through the interface (see Settings.Transparency).
    public bool TransparentWindow { get; set; }

    // No graphics card usable: Windows draws on the processor (WARP), effects like the frosted glass are left out.
    public bool SoftwareRendering { get; set; }

    public Camera Camera { get; } = new();

    // Width / height of the 3D view at the last frame drawn.
    public float ViewAspect { get; set; } = 16f / 9f;

    // Where the models of the map shown come from, for measuring what a place costs; null while no map is loaded.
    public ViewCost.Sources? CostSources()
    {
        if (Other is { } other)
        {
            if (other.Library is not { } library || other.Models is not { } models)
                return null;
            var textures = other.Textures is { } catalog ? new TextureResolver(catalog, other.TextureReader, other.TexturePool) : null;
            return new ViewCost.Sources(library, models, other.ModelReader, textures);
        }
        var (maps, catalogModels, reader, textureCatalog, textureReader) = World.ModelSources();
        if (maps is null || catalogModels is null || reader is null)
            return null;
        return new ViewCost.Sources(maps, catalogModels, reader,
            textureCatalog is not null && textureReader is not null ? new TextureResolver(textureCatalog, textureReader) : null);
    }

    // Live link with the game (noderunner-link resource of the local FiveM server).
    public Editor.GameLinkHost Link { get; } = new();

    // Sounds played by the viewer and the audio zones (one at a time).
    public Audio.SoundOutput Sound { get; } = new();

    public WorldLoader World { get; }

    // GTA IV: the folder found on this computer (null if none) and the files opened when it is the session's game.
    public string? Gta4Folder { get; private set; }
    public Gta4World Gta4 { get; } = new();
    public GameKind ActiveGame { get; set; } = GameKind.Gta5;
    public bool IsGta4 => ActiveGame == GameKind.Gta4;
    public GameFeatures Features => GameFeatures.Of(ActiveGame);

    // GTA III / Vice City / San Andreas: the folder of each game found on this computer, and the files opened when one
    // is the session's game.
    public IReadOnlyDictionary<ClassicGame, string> ClassicFolders { get; private set; } = new Dictionary<ClassicGame, string>();
    public ClassicWorld Classic { get; } = new();
    public bool IsClassic => ActiveGame.Classic() is not null;

    // Red Dead Redemption: the folder found on this computer (null if none) and the files opened when it is the session's
    // game.
    public string? RdrFolder { get; private set; }
    public RdrWorld Rdr { get; }
    public bool IsRdr => ActiveGame == GameKind.RedDead;

    // Manhunt 2: the folder found on this computer (null if none) and the files opened when it is the session's game.
    public string? Manhunt2Folder { get; private set; }
    public Mh2World Manhunt2 { get; } = new();
    public bool IsManhunt2 => ActiveGame == GameKind.Manhunt2;

    // Another game of the trilogy to show instead of the current one (handled by the main window).
    public GameKind? GameSwitchRequest { get; set; }

    // Opens another game of the trilogy in place of the current one.
    public void SwitchClassicGame(GameKind game)
    {
        if (game.Classic() is not { } classic || !ClassicFolders.TryGetValue(classic, out var folder) || Classic.IsBusy)
            return;
        ActiveGame = game;
        Settings.LastGame = game;
        Settings.LastClassicGame = game;
        SaveSettings();
        Classic.Load(folder, classic);
    }

    // Any game but GTA V: its map is shown read only, from Other.
    public bool IsOtherGame => ActiveGame != GameKind.Gta5;

    // Hour of the game open: each game keeps its own (AppSettings.GameScenes), GTA V's is never changed by another.
    public float TimeOfDay
    {
        get => Settings.TimeOfDayIn(ActiveGame);
        set => Settings.SetTimeOfDay(ActiveGame, value);
    }
    public IOtherWorld? Other => ActiveGame switch
    {
        GameKind.Gta5 => null,
        GameKind.Gta4 => Gta4,
        GameKind.RedDead => Rdr,
        GameKind.Manhunt2 => Manhunt2,
        _ => Classic,
    };

    // The map shown: GTA V's or the other game's.
    public MapLibrary? ShownMaps => Other is { } other ? other.Library : World.Maps;
    public HashNames? ShownNames => Other is { } other ? other.Names : World.Names;

    // Another game than GTA V: the object clicked in the 3D view (read only), forgotten when another map is shown.
    public MapEntity? Gta4Selection
    {
        get => _gta4SelectionMaps is not null && _gta4SelectionMaps == Other?.Library ? _gta4Selection : null;
        set
        {
            _gta4Selection = value;
            _gta4SelectionMaps = value is null ? null : Other?.Library;
        }
    }

    private MapEntity? _gta4Selection;
    private MapLibrary? _gta4SelectionMaps;

    // The main selected object (the last one clicked), null if none.
    public MapEntity? Selection => SelectedEntities is [.., var last] ? last : null;

    public IReadOnlyList<MapEntity> SelectedEntities
    {
        get
        {
            if (_selectionLibrary != World.Maps)
                return [];
            _selection.RemoveAll(IsGone);
            return _selection;
        }
    }

    private static bool IsGone(MapEntity entity) => entity is { IsDeleted: true } or { Interior.IsDeleted: true };

    private readonly List<MapEntity> _selection = [];
    private MapLibrary? _selectionLibrary;

    // A node of the road network selected in the 3D view (an object selection clears it). Forgotten when the network is
    // read again (map loading).
    // The last one clicked of SelectedPathNodes; setting it selects that node alone.
    public Data.Paths.PathNode? SelectedPathNode
    {
        get => SelectedPathNodes is [.., var last] ? last : null;
        set
        {
            if (value is not null && IsItemLocked(() => NodeRunner.App.Online.SelectedItem.Node(value)))
                return;
            _selectedNodes.Clear();
            if (value is not null)
                _selectedNodes.Add(value);
            _selectedNodeNetwork = World.PathNetwork;
        }
    }

    // Nodes selected together (Ctrl or Shift + click), in the order they were clicked.
    public IReadOnlyList<Data.Paths.PathNode> SelectedPathNodes => _selectedNodeNetwork == World.PathNetwork ? _selectedNodes : [];

    // Adds the node to the selected nodes, or takes it out when it is in already. Objects are let go.
    public void TogglePathNode(Data.Paths.PathNode node)
    {
        if (_selectedNodeNetwork != World.PathNetwork || _selection.Count > 0)
        {
            var kept = SelectedPathNodes.ToList();
            Select(null);
            _selectedNodes.AddRange(kept);
            _selectedNodeNetwork = World.PathNetwork;
        }
        if (_selectedNodes.Remove(node) || IsItemLocked(() => NodeRunner.App.Online.SelectedItem.Node(node)))
            return;
        _selectedNodes.Add(node);
    }

    private readonly List<Data.Paths.PathNode> _selectedNodes = [];
    private Data.Paths.PathNetwork? _selectedNodeNetwork;

    // A scenario point selected in the 3D view (an object selection clears it). Forgotten when the scenarios are read
    // again (map loading).
    public Data.Scenarios.ScenarioPoint? SelectedScenario
    {
        get => _selectedScenarioSet == World.Scenarios && _selectedScenario is { Region: { } region } point
               && point.Index < region.Points.Count && region.Points[point.Index] == point ? point : null;
        set
        {
            _selectedScenario = value;
            _selectedScenarioSet = World.Scenarios;
        }
    }

    private Data.Scenarios.ScenarioPoint? _selectedScenario;
    private Data.Scenarios.ScenarioSet? _selectedScenarioSet;

    // A box or a mesh of an occluder map file selected in the 3D view (an object selection clears it). Forgotten when
    // the map is loaded again.
    public OccluderSelection? SelectedOccluder
    {
        get => _selectedOccluderLibrary == World.Maps && _selectedOccluder is { } o && !o.File.IsDeleted(o.Kind, o.Index) ? o : null;
        set
        {
            if (value is not null && IsItemLocked(() => NodeRunner.App.Online.SelectedItem.Occluder(value)))
                return;
            _selectedOccluder = value;
            _selectedOccluderLibrary = World.Maps;
        }
    }

    private OccluderSelection? _selectedOccluder;
    private MapLibrary? _selectedOccluderLibrary;

    // A room of an interior selected in the 3D view or in the interior's properties (an object selection clears it).
    public RoomSelection? SelectedRoom
    {
        get => _selectedRoomLibrary == World.Maps && _selectedRoom is { Interior.IsDeleted: false } room ? room : null;
        private set
        {
            if (value is not null && IsItemLocked(() => World.Maps is { } library ? NodeRunner.App.Online.SelectedItem.Room(library, value) : null))
                return;
            _selectedRoom = value;
            _selectedRoomLibrary = World.Maps;
        }
    }

    private RoomSelection? _selectedRoom;
    private MapLibrary? _selectedRoomLibrary;

    public void SelectRoom(RoomSelection room)
    {
        Select(null);
        SelectedRoom = room;
    }

    // A portal of an interior, selected the same way as a room.
    public RoomSelection? SelectedPortal
    {
        get => _selectedPortalLibrary == World.Maps && _selectedPortal is { Interior.IsDeleted: false } portal ? portal : null;
        private set
        {
            if (value is not null && IsItemLocked(() => World.Maps is { } library ? NodeRunner.App.Online.SelectedItem.Room(library, value, portal: true) : null))
                return;
            _selectedPortal = value;
            _selectedPortalLibrary = World.Maps;
        }
    }

    private RoomSelection? _selectedPortal;
    private MapLibrary? _selectedPortalLibrary;

    public void SelectPortal(RoomSelection portal)
    {
        Select(null);
        SelectedPortal = portal;
    }

    // A parking spot selected in the 3D view (an object selection clears it). Forgotten when the map is loaded again.
    public CarGeneratorSelection? SelectedCarGenerator
    {
        get => _selectedCarGeneratorLibrary == World.Maps && _selectedCarGenerator is { Spot: not null } s ? s : null;
        set
        {
            if (value is not null && IsItemLocked(() => World.Maps is { } library ? NodeRunner.App.Online.SelectedItem.CarGenerator(library, value) : null))
                return;
            _selectedCarGenerator = value;
            _selectedCarGeneratorLibrary = World.Maps;
        }
    }

    private CarGeneratorSelection? _selectedCarGenerator;

    // A timecycle zone selected in the 3D view (an object selection clears it). Forgotten when the map is loaded again.
    public TimecycleSelection? SelectedTimecycle
    {
        get => _selectedTimecycleLibrary == World.Maps && _selectedTimecycle is { Zone: not null } z ? z : null;
        set
        {
            if (value is not null && IsItemLocked(() => World.Maps is { } library ? NodeRunner.App.Online.SelectedItem.Timecycle(library, value) : null))
                return;
            _selectedTimecycle = value;
            _selectedTimecycleLibrary = World.Maps;
        }
    }

    private TimecycleSelection? _selectedTimecycle;
    private MapLibrary? _selectedTimecycleLibrary;

    // A distant light selected in the 3D view (an object selection clears it). Forgotten when the map is loaded again.
    public LodLightSelection? SelectedLodLight
    {
        get => _selectedLodLightLibrary == World.Maps && _selectedLodLight is { Light: not null } l ? l : null;
        set
        {
            if (value is not null && IsItemLocked(() => World.Maps is { } library ? NodeRunner.App.Online.SelectedItem.Light(library, value) : null))
                return;
            _selectedLodLight = value;
            _selectedLodLightLibrary = World.Maps;
        }
    }

    private LodLightSelection? _selectedLodLight;

    // An ambient zone or a static emitter selected in the 3D view (read-only). Forgotten when the map is loaded again.
    public AudioSelection? SelectedAudio
    {
        get => _selectedAudioLibrary == World.Maps ? _selectedAudio : null;
        set
        {
            _selectedAudio = value;
            _selectedAudioLibrary = World.Maps;
        }
    }

    private AudioSelection? _selectedAudio;

    // A point of a train track selected in the 3D view (read-only). Forgotten when the tracks are read again.
    public TrainNodeSelection? SelectedTrainNode
    {
        get => _selectedTrainNode is { } s && _selectedTrainSet is { } set && set == World.TrainTracks ? s : null;
        set
        {
            _selectedTrainNode = value;
            _selectedTrainSet = value is null ? null : World.TrainTracks;
        }
    }

    private TrainNodeSelection? _selectedTrainNode;
    private NodeRunner.Data.Trains.TrainTrackSet? _selectedTrainSet;
    private MapLibrary? _selectedAudioLibrary;
    private MapLibrary? _selectedLodLightLibrary;
    private MapLibrary? _selectedCarGeneratorLibrary;

    public void Select(MapEntity? entity)
    {
        if (entity is not null && IsLocked(entity))
            return;
        _selection.Clear();
        Gta4Selection = null;
        SelectedPathNode = null;
        SelectedScenario = null;
        SelectedOccluder = null;
        SelectedCarGenerator = null;
        SelectedTimecycle = null;
        SelectedLodLight = null;
        SelectedAudio = null;
        SelectedTrainNode = null;
        SelectedRoom = null;
        SelectedPortal = null;
        if (entity is not null)
            _selection.Add(entity);
        _selectionLibrary = World.Maps;
    }

    public void SelectAll(IReadOnlyList<MapEntity> entities)
    {
        Select(null);
        var free = entities.Distinct().Where(e => Online?.LockedBy(e) is null).ToList();
        if (free.Count < entities.Distinct().Count())
            Notify(L($"{entities.Distinct().Count() - free.Count} objet(s) laissé(s) de côté : sélectionnés par un autre participant."), warning: true);
        _selection.AddRange(free);
    }

    // Online: an object another participant has selected cannot be selected here.
    private bool IsLocked(MapEntity entity)
    {
        if (Online?.LockedBy(entity) is not { } who)
            return false;
        Notify(L($"Objet sélectionné par {who} : verrouillé tant que cette personne le garde sélectionné."), warning: true);
        return true;
    }

    private bool IsItemLocked(Func<byte[]?> item)
    {
        if (Online?.LockedBy(item) is not { } who)
            return false;
        Notify(L($"Élément sélectionné par {who} : verrouillé tant que cette personne le garde sélectionné."), warning: true);
        return true;
    }

    // Takes these objects out of the selection.
    public void Deselect(IReadOnlyCollection<MapEntity> entities)
    {
        if (_selectionLibrary == World.Maps)
            _selection.RemoveAll(e => entities.Contains(e));
    }

    // The selected objects that can be moved, the main one last.
    public IReadOnlyList<MapEntity> EditableSelection => SelectedEntities.Where(e => e.CanEdit).ToList();

    // The selected objects that can be deleted (not those defined by an interior's archetype), the main one last.
    public IReadOnlyList<MapEntity> DeletableSelection => SelectedEntities.Where(e => e.CanDelete).ToList();

    public void ToggleSelect(MapEntity entity)
    {
        if (_selectionLibrary != World.Maps)
            Select(null);
        _selectedNodes.Clear();
        if (!_selection.Remove(entity) && !IsLocked(entity))
            _selection.Add(entity);
    }

    public bool IsSelected(MapEntity entity) => SelectedEntities.Contains(entity);

    // Read-only games only select; the tool kept in the settings is GTA V's and stays as it was.
    public TransformTool Tool
    {
        get => Features.Editing ? Settings.Tool : TransformTool.Select;
        set
        {
            if (!Features.Editing || Settings.Tool == value)
                return;
            Settings.Tool = value;
            SaveSettings();
        }
    }

    // Collision pieces the export will remove (deleted buildings), drawn in red in the 3D view while the export
    // window shows them; null otherwise.
    public IReadOnlyList<CollisionFileCut>? CollisionPreview { get; set; }

    public CollisionFileCut? CollisionPreviewHovered { get; set; }

    // Occluders the export will remove (deleted buildings), drawn in blue like CollisionPreview; null otherwise.
    public IReadOnlyList<OccluderFileCut>? OcclusionPreview { get; set; }

    public OccluderFileCut? OcclusionPreviewHovered { get; set; }

    public DeletionPlan? PendingDeletion { get; private set; }

    public void RequestDelete()
    {
        if (DeletableSelection is { Count: > 0 } targets)
            PendingDeletion = DeletionPlan.For(targets);
    }

    public void CancelDelete() => PendingDeletion = null;

    public void ConfirmDelete()
    {
        if (PendingDeletion is not { } plan || World.Maps is not { } library)
            return;
        PendingDeletion = null;
        string name = plan.Targets.Count > 1 ? $"{plan.Targets.Count} objets"
            : World.Names?.Describe(plan.Target.ArchetypeHash) ?? $"0x{plan.Target.ArchetypeHash:X8}";
        History.Add(DeleteEdit.Apply(library, plan, L($"Supprimer {name}")));
        Select(null);
        NotifyUndoable(L($"Supprimé : {name}"));
    }

    // Object type to add, waiting for the main form to find the ground at the centre of the 3D view; 0 if none.
    public uint PlaceRequest { get; set; }

    // Prop library action asked from a panel, carried out by the main window (dialogs).
    public LibraryAction LibraryRequest { get; set; }

    // A plaque to make from an image and add to the prop library (Create > Prop from an image), by the main window.
    public (string Image, ImageProp.Options Options)? ImagePropRequest { get; set; }

    // A free name for a prop made by NodeRunner: no object type of the game or of a project has it, except the library
    // pack of that name (made again).
    public bool IsFreePropName(string name) =>
        InteriorCreation.IsValidName(name)
        && (World.Maps?.GetArchetype(Data.Hashing.Joaat.Hash(name)) is null || Directory.Exists(Path.Combine(LibraryFolder, name)));

    // A file dialog asked from a panel, shown by the main window after the frame (a dialog blocks the frame); it gets
    // the window to own the dialog.
    public Action<IWin32Window>? DialogRequest { get; set; }

    // Where to put the object of PlaceRequest: a point of the 3D view (0..1 of its width and height), null = its centre.
    public System.Numerics.Vector2? PlacePoint { get; set; }

    // Pictures of the library's props (Library panel).
    public World.LibraryThumbnails Thumbnails { get; private set; } = null!;

    // Result of the last editing command (add an object, put it on the ground...), shown a few seconds over the 3D view.
    public AppNotice? Notice
    {
        get => _notice;
        private set
        {
            _notice = value;
            if (value is not null)
                KeepInNoticeHistory(value);
        }
    }
    private AppNotice? _notice;

    // Past notices and save results, newest last, for the bell of the status bar.
    public const int NoticeHistoryLength = 100;
    private readonly List<AppNotice> _noticeHistory = [];
    public IReadOnlyList<AppNotice> NoticeHistory => _noticeHistory;
    public int UnseenNotices { get; private set; }

    public void MarkNoticesSeen() => UnseenNotices = 0;

    public void ClearNoticeHistory()
    {
        _noticeHistory.Clear();
        UnseenNotices = 0;
    }

    private void KeepInNoticeHistory(AppNotice notice)
    {
        if (_noticeHistory.Count == NoticeHistoryLength)
            _noticeHistory.RemoveAt(0);
        _noticeHistory.Add(notice);
        UnseenNotices = Math.Min(UnseenNotices + 1, NoticeHistoryLength);
    }

    public void Notify(string text, bool warning = false) => Notice = new AppNotice(text, warning, DateTime.Now, null);

    // Call right after History.Add: the notice offers an Undo button while that change is still the last one.
    public void NotifyUndoable(string text) => Notice = new AppNotice(text, false, DateTime.Now, History.NextUndo);

    // Adds an object of type archetypeHash standing on ground, in the project's own map, selects it and takes the
    // "move" tool.
    public void Place(uint archetypeHash, System.Numerics.Vector3 ground)
    {
        Notice = null;
        if (Online.BlocksType(archetypeHash) is { } blocked)
        {
            Notify(blocked, warning: true);
            return;
        }
        if (World.Maps is not { } library || ProjectMap(library) is not { } map)
            return;
        var archetype = library.GetArchetype(archetypeHash);
        // Front turned towards the camera, as the user usually looks at where the object goes.
        var entity = Adding.NewEntity(archetypeHash, archetype, Adding.StandingOn(ground, archetype), Adding.Facing(ground, Camera.Position));
        // The point found in the picture may be a tree top or a model without collision: rest on the collision below.
        if (GroundPosition(entity, archetype) is { } onCollision)
            entity.SetPlacement(onCollision, entity.Orientation, entity.Scale);
        SelectAll(Add(library, map, entity));
        if (Tool == TransformTool.Select)
            Tool = TransformTool.Move;
    }

    public PropPlacement Placing { get; } = new();

    // The merge conflict looked at in the conflicts window, shown in the 3D view in each version.
    public MergeGhosts MergeGhosts { get; } = new();

    public void ShowMergeConflict(MergeConflict? conflict) => MergeGhosts.Show(conflict, World);

    // Object type the user wanted to place without a project: placing starts once a project is open and its map loaded.
    public uint? PlaceOnceProjectOpen { get; set; }

    // Starts placing objects of type archetypeHash with the mouse (each click adds one, Escape ends).
    public void StartPlacement(uint archetypeHash)
    {
        Notice = null;
        if (Project is null)
        {
            PlaceOnceProjectOpen = archetypeHash;
            return;
        }
        if (Online.BlocksType(archetypeHash) is { } blocked)
        {
            Notify(blocked, warning: true);
            return;
        }
        if (World.Maps?.GetArchetype(archetypeHash) is not { } archetype || ProjectMap(World.Maps) is null)
            return;
        StopPlacement();
        string name = World.Names?.Describe(archetypeHash) ?? $"0x{archetypeHash:X8}";
        var model = archetype.Kind != ArchetypeKind.Interior && World.Models?.Locate(archetype) is { } location
            ? new ViewerItem(name, ViewerKind.Object, location) : null;
        var forward = Camera.Forward;
        float yaw = MathF.Round(MathF.Atan2(forward.X, -forward.Y) * 180f / MathF.PI / SurfacePlacement.FineStep) * SurfacePlacement.FineStep;
        Placing.Start(archetypeHash, name, archetype, model, World, yaw);
        if (Tool != TransformTool.Select)
            Tool = TransformTool.Select;
    }

    // Whether a row can be extended from this object: an editable prop of a known type with a length, in a project.
    public bool CanExtendRow(MapEntity entity) =>
        Project is not null && entity.CanEdit && !entity.IsInterior && !IsGone(entity)
        && World.Maps?.GetArchetype(entity.ArchetypeHash) is { Kind: not ArchetypeKind.Interior } archetype
        && MathF.Max(archetype.BoundsMax.X - archetype.BoundsMin.X, archetype.BoundsMax.Y - archetype.BoundsMin.Y) >= 0.05f;

    // Starts extending a row of copies of entity (fence, wall...) with the mouse: each click adds the copies up to the
    // mouse and the row goes on from the last one.
    public void StartRow(MapEntity entity)
    {
        if (!CanExtendRow(entity))
            return;
        StartPlacement(entity.ArchetypeHash);
        if (Placing.IsActive)
            Placing.RowFrom = entity;
    }

    // Adds the copies of a row in one step; the last one is where the row goes on from.
    public IReadOnlyList<MapEntity>? AddRow(MapEntity from, RowPlacement.Layout row)
    {
        if (row.Modules.Count == 0)
            return null;
        if (Online.BlocksType(from.ArchetypeHash) is { } blocked)
        {
            Notify(blocked, warning: true);
            return null;
        }
        if (World.Maps is not { } library || ProjectMap(library) is not { } map)
            return null;
        var archetype = library.GetArchetype(from.ArchetypeHash);
        var entities = row.Modules.Select(m =>
        {
            var entity = Adding.NewEntity(from.ArchetypeHash, archetype, m.Position, m.Orientation);
            entity.SetPlacement(m.Position, m.Orientation, from.Scale);
            return entity;
        }).ToList();
        string name = World.Names?.Describe(from.ArchetypeHash) ?? $"0x{from.ArchetypeHash:X8}";
        string description = L($"Prolonger {name} : {entities.Count} module(s)");
        if (AddToInterior(library, entities, description) is { } inside)
            return inside;
        History.Add(AddEdit.Apply(library, map, entities, description));
        return entities;
    }

    // Ends the placement; the objects added are selected.
    // "Stick to the aimed surface": the selected object follows the mouse over the surfaces (floor, wall, roof,
    // furniture) as when a prop is placed; a click moves it there.
    public bool CanMoveToSurface(MapEntity entity) =>
        Project is not null && !entity.IsInterior && EditableSelection is [var only] && only == entity;

    public void StartMoveToSurface(MapEntity entity)
    {
        Notice = null;
        if (!CanMoveToSurface(entity) || World.Maps?.GetArchetype(entity.ArchetypeHash) is not { } archetype)
            return;
        StopPlacement();
        string name = World.Names?.Describe(entity.ArchetypeHash) ?? $"0x{entity.ArchetypeHash:X8}";
        var model = World.Models?.Locate(archetype) is { } location ? new ViewerItem(name, ViewerKind.Object, location) : null;
        // Keeps its heading when it goes onto a floor.
        var forward = System.Numerics.Vector3.Transform(System.Numerics.Vector3.UnitY, entity.Orientation);
        float yaw = SurfacePlacement.FacingDegrees(forward with { Z = 0f });
        Placing.Start(entity.ArchetypeHash, name, archetype, model, World, yaw);
        Placing.Moving = entity;
        Placing.Scale = entity.Scale;
        if (Tool != TransformTool.Select)
            Tool = TransformTool.Select;
    }

    public void MoveToSurface(System.Numerics.Vector3 position, System.Numerics.Quaternion orientation)
    {
        if (Placing.Moving is not { } entity)
            return;
        var before = Placement.Of(entity);
        var after = new Placement(position, orientation, entity.Scale);
        after.ApplyTo(entity);
        History.Add(FollowCollision(new PlacementEdit(entity, before, after, L($"Coller {Placing.Name} contre la surface"))));
        StopPlacement();
        Select(entity);
    }

    public void StopPlacement()
    {
        if (!Placing.IsActive)
            return;
        Placing.Stop();
        if (Placing.Placed.Count > 0)
            SelectAll([.. Placing.Placed.Where(e => !IsGone(e))]);
        Placing.Placed.Clear();
    }

    // Adds an object exactly there (placement under the mouse); the objects added (in an interior: its definition's
    // copies), or null when it cannot be added.
    public IReadOnlyList<MapEntity>? PlaceAt(uint archetypeHash, System.Numerics.Vector3 position, System.Numerics.Quaternion orientation)
    {
        if (Online.BlocksType(archetypeHash) is { } blocked)
        {
            Notify(blocked, warning: true);
            return null;
        }
        if (World.Maps is not { } library || ProjectMap(library) is not { } map)
            return null;
        return Add(library, map, Adding.NewEntity(archetypeHash, library.GetArchetype(archetypeHash), position, orientation));
    }

    private IReadOnlyList<MapEntity> Add(MapLibrary library, MapData map, MapEntity entity)
    {
        string name = World.Names?.Describe(entity.ArchetypeHash) ?? $"0x{entity.ArchetypeHash:X8}";
        if (AddToInterior(library, [entity], L($"Ajouter {name}")) is { } inside)
            return inside;
        History.Add(AddEdit.Apply(library, map, entity, L($"Ajouter {name}")));
        return [entity];
    }

    // Moves the selected objects of the main selection's interior into its entity set setIndex (-1 = out of any set),
    // in every copy of the interior; the set is shown so that they stay in sight.
    public void MoveSelectionToEntitySet(int setIndex)
    {
        if (World.Maps is not { } library || Selection?.Interior is not { } instance || setIndex >= instance.EntitySets.Count)
            return;
        var target = setIndex >= 0 ? instance.EntitySets[setIndex] : null;
        var moving = SelectedEntities.Where(e => e.Interior == instance && e.Definition is not null && e.EntitySet != target).ToList();
        if (moving.Count == 0)
            return;
        string setName = target is null ? "" : World.Names?.Describe(target.NameHash) ?? $"0x{target.NameHash:X8}";
        string what = moving.Count == 1 ? World.Names?.Describe(moving[0].ArchetypeHash) ?? "l'objet" : $"{moving.Count} objets";
        var edit = EntitySetMoveEdit.Apply(library, moving, setIndex, target is null ? L($"Sortir {what} de son entity set") : L($"Ranger {what} dans {setName}"));
        History.Add(edit);
        if (target is not null)
            library.SetEntitySetActive(target, true);
        SelectAll(edit.Selection);
        Notify(target is null
            ? L($"{what} : sorti(s) de l'entity set, toujours affiché(s), dans toutes les copies de l'intérieur (enregistré dans son .ytyp).")
            : L($"{what} : rangé(s) dans l'entity set {setName}, dans toutes les copies de l'intérieur (enregistré dans son .ytyp)."));
    }

    // Puts the selected objects of the main selection's interior in a room (0 = limbo), or with AutomaticRoom each in
    // the smallest room around it, in every copy of the interior.
    public void SetSelectionRoom(int room)
    {
        if (World.Maps is not { } library || Selection?.Interior is not { } instance
            || library.GetArchetype(instance.ArchetypeHash) is not { Kind: Data.Maps.ArchetypeKind.Interior } archetype
            || room < AutomaticRoom || room >= archetype.InteriorRooms.Count)
            return;
        var objects = SelectedEntities.Where(e => e.Interior == instance && e.Definition is not null).ToList();
        var rooms = objects.Select(e => room != AutomaticRoom ? room
            : Math.Max(0, Adding.RoomAt(instance, archetype, e.Position + new System.Numerics.Vector3(0, 0, RoomProbeHeight)))).ToList();
        var changing = objects.Select((e, i) => (Entity: e, Room: rooms[i])).Where(c => c.Entity.InteriorRoom != c.Room).ToList();
        if (changing.Count == 0)
        {
            Notify(objects.Count == 1 ? L("L'objet est déjà dans cette salle.") : L("Les objets sont déjà dans ces salles."));
            return;
        }
        string what = changing.Count == 1 ? World.Names?.Describe(changing[0].Entity.ArchetypeHash) ?? "l'objet" : $"{changing.Count} objets";
        string RoomLabel(int r) => r == 0 ? "limbo" : archetype.InteriorRooms[r].Name is { Length: > 0 } name ? name : $"salle {r}";
        string target = changing.Select(c => c.Room).Distinct().Count() == 1 ? RoomLabel(changing[0].Room) : L("leurs salles");
        var edit = EntityRoomEdit.Apply(library, [.. changing.Select(c => c.Entity)], [.. changing.Select(c => c.Room)], L($"Mettre {what} dans {target}"));
        History.Add(edit);
        SelectAll(edit.Selection);
        Notify(L($"{what} : dans {target}, dans toutes les copies de l'intérieur (enregistré dans son .ytyp au Ctrl+S)."));
    }

    // Attaches the selected objects of the main selection's interior to a portal (in no room, as in the game's files),
    // or takes them off it (-1: back to the room around them), in every copy of the interior.
    public void SetSelectionPortal(int portal)
    {
        if (World.Maps is not { } library || Selection?.Interior is not { } instance
            || library.GetArchetype(instance.ArchetypeHash) is not { Kind: Data.Maps.ArchetypeKind.Interior } archetype
            || portal < -1 || portal >= archetype.InteriorPortals.Count)
            return;
        var objects = SelectedEntities.Where(e => e.Interior == instance && e.Definition is not null && e.InteriorPortal != portal).ToList();
        if (objects.Count == 0)
            return;
        var places = objects.Select(e => portal >= 0 ? (-1, portal)
            : (Math.Max(0, Adding.RoomAt(instance, archetype, e.Position + new System.Numerics.Vector3(0, 0, RoomProbeHeight))), -1)).ToList();
        string what = objects.Count == 1 ? World.Names?.Describe(objects[0].ArchetypeHash) ?? "l'objet" : $"{objects.Count} objets";
        var edit = EntityPortalEdit.Apply(library, objects, places, portal >= 0 ? L($"Rattacher {what} au portail {portal}") : L($"Détacher {what} de son portail"));
        History.Add(edit);
        SelectAll(edit.Selection);
        Notify(portal >= 0
            ? L($"{what} : rattaché(s) au portail {portal}, dans toutes les copies de l'intérieur (enregistré dans son .ytyp au Ctrl+S).")
            : L($"{what} : détaché(s) du portail, rangé(s) dans la salle autour."));
    }

    // Gives the selected objects another type (model), same place; objects of interiors are left out.
    public void SetSelectionArchetype(uint archetypeHash)
    {
        if (Online.BlocksType(archetypeHash) is { } blocked)
        {
            Notify(blocked, warning: true);
            return;
        }
        if (World.Maps is not { } library || library.GetArchetype(archetypeHash) is not { } archetype
            || archetype.Kind == Data.Maps.ArchetypeKind.Interior)
            return;
        var changing = SelectedEntities.Where(e => ArchetypeEdit.CanChange(e) && e.ArchetypeHash != archetypeHash).ToList();
        if (changing.Count == 0)
            return;
        string name = World.Names?.Describe(archetypeHash) ?? $"0x{archetypeHash:X8}";
        string what = changing.Count == 1 ? World.Names?.Describe(changing[0].ArchetypeHash) ?? $"0x{changing[0].ArchetypeHash:X8}" : L($"{changing.Count} objets");
        var edit = ArchetypeEdit.Apply(changing, archetypeHash, L($"Remplacer {what} par {name}"));
        History.Add(edit);
        SelectAll(edit.Selection);
        Notify(L($"{what} remplacé(s) par {name}."));
    }

    // A new guid for each of these objects (copies sharing theirs with another object), unused anywhere on the map.
    public void GiveNewGuids(IReadOnlyList<Data.Maps.MapEntity> copies)
    {
        if (World.Maps is not { } library)
            return;
        var alive = copies.Where(e => !e.IsDeleted).ToList();
        if (alive.Count == 0)
            return;
        var used = library.Maps.SelectMany(m => m.Entities).Select(e => e.Guid).ToHashSet();
        var guids = DuplicateGuids.NewGuids(alive.Count, used, Random.Shared);
        History.Add(GuidEdit.Apply(alive, guids, L($"Nouveau guid pour {alive.Count} copie(s)")));
        NotifyUndoable(L($"{alive.Count} copie(s) ont reçu un nouveau guid. Ctrl+Z pour annuler."));
    }

    // Drops these objects' links to a lower-detail parent (broken, or ignored by the game).
    public void CutLodLinks(IReadOnlyList<Data.Maps.MapEntity> entities)
    {
        var alive = entities.Where(e => !e.IsDeleted && (!e.IsLodLinkCut || e.ChosenLodParent is not null)).ToList();
        if (alive.Count == 0)
            return;
        History.Add(LodLinkCutEdit.Apply(alive, L($"Retirer le lien LOD de {alive.Count} objet(s)")));
        NotifyUndoable(L($"Lien LOD retiré pour {alive.Count} objet(s). Ctrl+Z pour annuler."));
    }

    // Objects waiting for a click on their lower-detail parent in the 3D view; forgotten once the selection changes.
    public IReadOnlyList<Data.Maps.MapEntity>? LodParentPicking
    {
        get => _lodParentPicking is { } picking && picking.SequenceEqual(SelectedEntities) ? picking : null;
        set => _lodParentPicking = value?.ToArray();
    }

    private IReadOnlyList<Data.Maps.MapEntity>? _lodParentPicking;

    // Gives these objects a lower-detail parent (clicked in the 3D view).
    public void LinkLodParent(IReadOnlyList<Data.Maps.MapEntity> children, Data.Maps.MapEntity parent)
    {
        var alive = children.Where(e => !e.IsDeleted).ToList();
        if (alive.Count == 0 || parent.IsDeleted)
            return;
        string? refusal = LodLinks.Check(alive, parent) switch
        {
            LodLinks.Refusal.SameObject => L("Un objet ne peut pas être son propre LOD : cliquez sur un autre objet."),
            LodLinks.Refusal.InsideInterior => L("Les objets d'un intérieur (MLO) n'ont pas de lien LOD."),
            LodLinks.Refusal.OtherParentMap => L("Le YMAP de cet objet a déjà un YMAP parent : le LOD doit être dans ce YMAP parent ou dans le même YMAP."),
            LodLinks.Refusal.NotCoarser => L("Le LOD doit être moins détaillé que ses enfants : changez d'abord son niveau de détail."),
            _ => null,
        };
        if (refusal is not null)
        {
            Notify(refusal, warning: true);
            return;
        }
        string name = World.Names?.Describe(parent.ArchetypeHash) ?? L("l'objet");
        History.Add(LodParentEdit.Apply(alive, parent, L($"Lier {alive.Count} objet(s) au LOD {name}")));
        LodParentPicking = null;
        NotifyUndoable(L($"{alive.Count} objet(s) liés au LOD {name}. Ctrl+Z pour annuler."));
    }

    // Gives the selected doors another door model, fitted in their frame.
    public void ReplaceSelectedDoors(uint archetypeHash)
    {
        if (World.Maps is not { } library || library.GetArchetype(archetypeHash) is not { } to)
            return;
        var names = World.Names;
        var doors = SelectedEntities.Where(e => ArchetypeEdit.CanChange(e) && e.ArchetypeHash != archetypeHash
            && Doors.IsDoor(names?.TryGet(e.ArchetypeHash)) && library.GetArchetype(e.ArchetypeHash) is not null).ToList();
        if (doors.Count == 0)
        {
            Notify(SelectedEntities.Any(e => !ArchetypeEdit.CanChange(e))
                ? L("Les portes des intérieurs (MLO) ne peuvent pas encore changer de modèle.") : L("Aucune porte à remplacer."));
            return;
        }
        string name = names?.Describe(archetypeHash) ?? $"0x{archetypeHash:X8}";
        string toName = names?.TryGet(archetypeHash) ?? name;
        var widths = doors.Select(d => library.GetArchetype(d.ArchetypeHash)!).Select(a => a.BoundsMax.X - a.BoundsMin.X).ToList();
        var after = doors.Select(d => DoorReplaceEdit.Fit(d, library.GetArchetype(d.ArchetypeHash)!, to, toName)).ToList();
        string what = doors.Count == 1 ? names?.Describe(doors[0].ArchetypeHash) ?? L("la porte") : L($"{doors.Count} portes");
        var edit = DoorReplaceEdit.Apply(doors, archetypeHash, after, L($"Remplacer {what} par {name}"));
        History.Add(edit);
        SelectAll(edit.Selection);
        float wider = (to.BoundsMax.X - to.BoundsMin.X) - widths.Max();
        float narrower = (to.BoundsMax.X - to.BoundsMin.X) - widths.Min();
        Notify(wider > 0.05f ? L($"{what} remplacée(s) par {name} : {wider * 100:0} cm plus large, elle peut entrer dans le mur.")
            : narrower < -0.05f ? L($"{what} remplacée(s) par {name} : {-narrower * 100:0} cm plus étroite, un jour peut rester.")
            : L($"{what} remplacée(s) par {name}, recalée(s) dans l'encadrement."));
    }

    public const int AutomaticRoom = -2;

    // Lift of the point tested against the rooms: an object standing on a floor is just above the room's bottom.
    private const float RoomProbeHeight = 0.3f;

    // New objects placed in a room of an interior go into the interior's archetype (.ytyp), as the game draws the
    // objects of a map file (.ymap) badly inside interiors; null when the group's first object is in no room.
    private IReadOnlyList<MapEntity>? AddToInterior(MapLibrary library, IReadOnlyList<MapEntity> entities, string description)
    {
        var probe = entities[0].Position + new System.Numerics.Vector3(0, 0, RoomProbeHeight);
        foreach (var instance in library.EntitiesAround(new System.Numerics.Vector2(probe.X, probe.Y), InteriorSearchRadius))
        {
            if (!instance.IsInterior || library.GetArchetype(instance.ArchetypeHash) is not { Kind: Data.Maps.ArchetypeKind.Interior } archetype
                || Adding.RoomAt(instance, archetype, probe) is not (> 0 and var room))
                continue;
            var definitions = entities.Select(e =>
            {
                int own = Adding.RoomAt(instance, archetype, e.Position + new System.Numerics.Vector3(0, 0, RoomProbeHeight));
                return Adding.InteriorDefinition(e, instance, own > 0 ? own : room);
            }).ToList();
            var edit = InteriorAddEdit.Apply(library, instance, definitions, description);
            History.Add(edit);
            string roomName = archetype.InteriorRooms[room].Name;
            Notify(L($"Ajouté à l'intérieur {World.Names?.Describe(instance.ArchetypeHash) ?? ""} (salle {roomName}) : enregistré dans son .ytyp, dans toutes ses copies."));
            return edit.Selection;
        }
        return null;
    }

    // Interiors are found by their origin: the biggest ones (tunnels) span a few hundred metres.
    private const float InteriorSearchRadius = 400f;

    public CollisionQuery CollisionQuery { get; } = new();

    // Model workshop in a tab beside the map: open, shown in place of the 3D view, brought to the front at the next frame.
    public bool WorkshopOpen { get; set; }
    public bool WorkshopShown { get; set; }

    // The workshop in its own window (another screen) instead of a tab; while a tab, whether it covers the 3D view.
    public bool WorkshopDetached { get; set; }
    public bool WorkshopCoversMap { get; set; }
    public bool WorkshopFront { get; set; }

    // A map object whose model is to open in the workshop.
    public NodeRunner.Data.Maps.MapEntity? WorkshopRequest { get; set; }

    // The map object the workshop's model was opened from (null: from the viewer), and whether the map around it is
    // drawn in grey in the workshop.
    public NodeRunner.Data.Maps.MapEntity? WorkshopEntity { get; set; }
    public bool WorkshopShowsMap { get; set; }

    // Ped viewer tab beside the map: open, shown in place of the 3D view, brought to the front at the next frame.
    public bool PedOpen { get; set; }
    public bool PedShown { get; set; }
    public bool PedFront { get; set; }

    // Cutscene viewer open: Scene lists the cutscenes, the one chosen plays on the map.
    public bool CutsceneOpen { get; set; }

    // Vehicle recording viewer open: Scene lists the recordings, those ticked play together on the map.
    public bool RecordingOpen { get; set; }

    // A tab (workshop or ped viewer) is drawn over the 3D view: the map is not drawn nor edited.
    public bool MapCovered => WorkshopCoversMap || PedShown;

    // Doors opened in the 3D view (display only).
    public DoorAnimator OpenDoors { get; } = new();

    // Opens or closes the door (with its other leaf, for a double door) or each door in the 3D view.
    public void ToggleDoors(IReadOnlyList<MapEntity> doors)
    {
        if (doors.Count == 1 && World.Maps is { } library && DoorAnimator.Partner(doors[0], library, World.Names) is { } partner)
            doors = [doors[0], partner];
        bool open = !doors.Any(OpenDoors.IsOpen);
        string? message = null;
        foreach (var door in doors)
            message = OpenDoors.Set(door, open, this) ?? message;
        if (message is not null)
            Notify(message, warning: true);
    }

    // Position that puts the object on the collision below it, or null when the collisions are not loaded yet or
    // nothing lies below.
    public System.Numerics.Vector3? GroundPosition(MapEntity entity, Archetype? archetype)
    {
        if (World.Collisions is null)
            return null;
        var box = GroundSnap.WorldBox(entity, archetype) ?? (entity.Position, entity.Position);
        // Everything below the start of the rays, down to the bottom of the map.
        var collisions = CollisionQuery.CollisionIn(World,
            box.Min with { Z = -1000f }, box.Max with { Z = GroundSnap.StartHeight(box.Min.Z, box.Max.Z) }, CollisionEdits);
        return GroundSnap.Snap(entity, archetype, collisions);
    }

    // Height of the collision below a point (rays start a little above it), or null when the collisions are not loaded
    // yet or nothing lies below.
    public float? GroundHeightAt(System.Numerics.Vector3 point)
    {
        if (World.Collisions is null)
            return null;
        float from = point.Z + GroundSnap.MaxRise;
        var collisions = CollisionQuery.CollisionIn(World, point with { Z = -1000f }, point with { Z = from }, CollisionEdits);
        return GroundSnap.HighestBelow(collisions, new System.Numerics.Vector2(point.X, point.Y), from);
    }

    // Moves each selected object up or down so that it rests on the collision below it.
    public void PutSelectionOnGround()
    {
        if (EditableSelection is not { Count: > 0 } entities || World.Maps is not { } library)
            return;
        if (World.Collisions is null)
        {
            Notify(L("Les collisions ne sont pas encore chargées."), warning: true);
            return;
        }

        var before = entities.Select(Placement.Of).ToArray();
        var moved = new List<(MapEntity Entity, float Height)>();
        int withoutGround = 0;
        foreach (var entity in entities)
        {
            if (GroundPosition(entity, library.GetArchetype(entity.ArchetypeHash)) is not { } position)
            {
                withoutGround++;
                continue;
            }
            float height = position.Z - entity.Position.Z;
            if (MathF.Abs(height) < 0.005f)
                continue;
            entity.SetPlacement(position, entity.Orientation, entity.Scale);
            moved.Add((entity, height));
        }

        string Name(MapEntity e) => World.Names?.Describe(e.ArchetypeHash) ?? $"0x{e.ArchetypeHash:X8}";
        string missing = withoutGround == 0 ? "" : L($" Aucune collision sous {withoutGround} objet(s).");
        if (moved.Count == 0)
        {
            if (withoutGround == entities.Count)
                Notify(CollisionQuery.Errors.Count > 0
                    ? L($"Collision illisible sous {Name(entities[^1])} : {CollisionQuery.Errors[0]}")
                    : entities.Count == 1 ? L($"Aucune collision sous {Name(entities[0])}.") : L("Aucune collision sous les objets sélectionnés."), warning: true);
            else
                Notify((entities.Count == 1 ? L($"{Name(entities[0])} est déjà posé au sol.") : L("Les objets sont déjà posés au sol.")) + missing, withoutGround > 0);
            return;
        }

        if (entities.Count == 1)
        {
            var (entity, height) = moved[0];
            History.Add(FollowCollision(new PlacementEdit(entity, before[0], Placement.Of(entity), L($"Poser au sol {Name(entity)}"))));
            Notify(L($"{Name(entity)} posé au sol ({(height < 0 ? L("descendu") : L("monté"))} de {MathF.Abs(height):0.00} m)."));
            return;
        }
        // One step for the whole selection (objects already on the ground included: they keep their place).
        History.Add(FollowCollision(new GroupPlacementEdit(entities, before, [.. entities.Select(Placement.Of)], L($"Poser au sol {entities.Count} objets"))));
        Notify(L($"{moved.Count} objet(s) posé(s) au sol sur {entities.Count}.{missing}"), withoutGround > 0);
    }

    public CopyFormat CopyFormat
    {
        get => Settings.CopyFormat;
        set
        {
            if (Settings.CopyFormat == value)
                return;
            Settings.CopyFormat = value;
            SaveSettings();
        }
    }

    public string FormatPosition(System.Numerics.Vector3 position, float? heading = null) =>
        PositionText.Position(position, heading, CopyFormat);

    public string FormatSelection() => PositionText.List(
        SelectedEntities.Select(e => new PositionItem(World.Names?.Describe(e.ArchetypeHash) ?? $"0x{e.ArchetypeHash:X8}", e.Position, Ui.FiveMFormat.Heading(e))),
        CopyFormat);

    public IReadOnlyList<CopiedObject> Copied { get; private set; } = [];

    // Ctrl+C: remembers the selected objects; an interior (MLO) is pasted as another instance of it, with its objects.
    public void CopySelection()
    {
        if (World.Maps is not { } library || SelectedEntities is not { Count: > 0 } selected)
            return;
        Copied = ObjectCopy.Copy(selected, library.GetArchetype);
        Notify(selected.Count > 1 ? L($"{selected.Count} objets copiés. Ctrl+V pour les coller au centre de la vue.")
            : selected[0].IsInterior ? L($"Intérieur {World.Names?.Describe(selected[0].ArchetypeHash) ?? ""} copié. Ctrl+V pour en placer une autre copie au centre de la vue (même .ytyp du jeu, mêmes objets).")
            : L($"{World.Names?.Describe(selected[0].ArchetypeHash) ?? L("Objet")} copié. Ctrl+V pour le coller au centre de la vue."));
    }

    public bool PasteRequest { get; set; }

    // Objects placed by the next paste instead of the copied ones (an assembly from the library).
    private ObjectAssembly? _assemblyToPlace;

    public string AssemblyFolder => Path.Combine(Paths.DataDirectory, "assemblages");

    // Saves the selected objects as an assembly shared by every project; returns an error, or null.
    public string? SaveAssembly(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return L("Donne un nom à l'assemblage.");
        if (World.Maps is not { } library || SelectedEntities is not { Count: > 0 } selected)
            return L("Sélectionne d'abord les objets à garder ensemble.");
        var objects = ObjectCopy.Copy(selected, library.GetArchetype);
        var names = selected.Select(e => World.Names?.Describe(e.ArchetypeHash) ?? $"0x{e.ArchetypeHash:X8}").ToList();
        try
        {
            ObjectAssemblies.Save(AssemblyFolder, new ObjectAssembly(name, objects, names));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        Notify(L($"Assemblage « {name} » enregistré ({objects.Count} objet(s)). Il est dans la Bibliothèque, pour tous les projets."));
        return null;
    }

    // Places the assembly like a paste: on the ground at the centre of the 3D view, selected, "move" tool taken.
    public void PlaceAssembly(ObjectAssembly assembly)
    {
        if (World.Maps is { } library && assembly.Objects.FirstOrDefault(o => library.GetArchetype(o.ArchetypeHash) is null) is { } missing)
        {
            int index = assembly.Objects.ToList().IndexOf(missing);
            string model = index < assembly.ModelNames.Count && assembly.ModelNames[index].Length > 0 ? assembly.ModelNames[index] : $"0x{missing.ArchetypeHash:X8}";
            Notify(L($"Assemblage « {assembly.Name} » : le modèle {model} est introuvable (pack de la bibliothèque retiré ?)."), warning: true);
            return;
        }
        _assemblyToPlace = assembly;
        PasteRequest = true;
    }

    // Adds the copied objects to the project's own map, the base of the group on ground; selects them and takes the
    // "move" tool.
    public void Paste(System.Numerics.Vector3 ground)
    {
        Notice = null;
        var assembly = _assemblyToPlace;
        _assemblyToPlace = null;
        var source = assembly?.Objects ?? Copied;
        if (source.Count == 0 || World.Maps is not { } library || ProjectMap(library) is not { } map)
            return;
        var pasted = ObjectCopy.Paste(source, ground, library.GetArchetype);
        string name = assembly is not null ? assembly.Name : pasted.Count == 1 ? World.Names?.Describe(pasted[0].ArchetypeHash) ?? $"0x{pasted[0].ArchetypeHash:X8}" : $"{pasted.Count} objets";
        // An interior never goes inside another one.
        string description = assembly is not null ? L($"Poser l'assemblage {name}") : L($"Coller {name}");
        if (!pasted.Any(e => e.IsInterior) && AddToInterior(library, pasted, description) is { } inside)
            pasted = inside;
        else
        {
            History.Add(AddEdit.Apply(library, map, pasted, description));
            if (pasted.FirstOrDefault(e => e.IsInterior) is { } interior)
                Notify(L($"Copie de l'intérieur {World.Names?.Describe(interior.ArchetypeHash) ?? ""} placée dans le YMAP du projet. Ses objets, salles et portails restent ceux de son .ytyp : les modifier change toutes ses copies."));
        }
        SelectAll(pasted);
        if (Tool == TransformTool.Select)
            Tool = TransformTool.Move;
    }

    // Takes the changes of otherFile (the same map file saved by another project or shipped by another resource) into
    // the loaded map, in one undo step: what only the other version changed is applied, conflicts keep ours.
    // Returns the result and the conflicts, described for the interface.
    public (string Text, bool Success, List<string> Conflicts) TakeChangesFrom(string otherFile, string owner)
    {
        var (merge, error) = PlanChangesFrom(otherFile, owner);
        return merge is null ? (error!, false, []) : ApplyMerge(merge);
    }

    // What taking the changes of otherFile would do, conflicts included (each one can then be given a choice).
    public (PendingMerge? Merge, string? Error) PlanChangesFrom(string otherFile, string owner)
    {
        string fileName = Path.GetFileName(otherFile);
        if (World.Maps is not { } library || World.Content is not { } content)
            return (null, L("La carte n'est pas chargée."));
        var map = library.Maps.FirstOrDefault(m => !m.IsCustom && m.FilePath is { } p
            && string.Equals(Path.GetFileName(p), fileName, StringComparison.OrdinalIgnoreCase));
        if (map?.FilePath is not { } gamePath || content.ReadFile(gamePath) is not { } gameBytes)
            return (null, L($"{fileName} n'est pas un YMAP de la carte chargée."));
        try
        {
            var reader = new YmapReader();
            var game = reader.Read(gameBytes);
            var theirs = reader.Read(ResourceFile.Read(File.ReadAllBytes(otherFile)).Content);
            return (new PendingMerge(otherFile, owner, MapMerge.Plan(game.Entities, map.Entities, theirs.Entities), History.Version), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (null, L($"Lecture impossible de {otherFile} : {ex.Message}"));
        }
    }

    // Applies a planned merge with the choices made on its conflicts. Planned before other edits: planned again, the
    // choices carried over.
    public (string Text, bool Success, List<string> Conflicts) ApplyMerge(PendingMerge merge)
    {
        if (World.Maps is not { } library)
            return (L("La carte n'est pas chargée."), false, []);
        string fileName = merge.FileName, owner = merge.Owner;
        var plan = merge.Plan;
        if (merge.Version != History.Version)
        {
            var (again, error) = PlanChangesFrom(merge.OtherFile, owner);
            if (again is null)
                return (error!, false, []);
            foreach (var conflict in again.Plan.Conflicts)
            {
                var before = plan.Conflicts.FirstOrDefault(c => c.Kind == conflict.Kind
                    && (c.Ours is not null ? ReferenceEquals(c.Ours, conflict.Ours) : c.ArchetypeHash == conflict.ArchetypeHash && c.Position == conflict.Position));
                if (before is not null)
                    conflict.Choice = before.Choice;
            }
            plan = again.Plan;
        }

        var names = World.Names;
        var kept = plan.Conflicts.Where(c => c.Choice == MergeChoice.Ours || !c.CanChoose).ToList();
        int decided = plan.Conflicts.Count - kept.Count;
        var conflicts = kept
            .Select(c => L($"{names?.Describe(c.ArchetypeHash) ?? $"0x{c.ArchetypeHash:X8}"} ({c.Position.X:0.0}, {c.Position.Y:0.0}, {c.Position.Z:0.0}) : {c.Reason}"))
            .ToList();
        if (plan.IsEmpty && decided == 0)
            return (plan.Conflicts.Count == 0 ? L($"Rien à reprendre : {fileName} a déjà tous les changements de « {owner} ».")
                : L($"Rien à reprendre de « {owner} » sans conflit."), plan.Conflicts.Count == 0, conflicts);

        MapData? addTo = null;
        var added = new List<MapEntity>();
        if (plan.Additions.Count > 0)
        {
            if ((addTo = ProjectMap(library)) is null)
                return (L("Ouvre ou crée d'abord un projet : les objets ajoutés par l'autre version vont dans le YMAP du projet."), false, conflicts);
            foreach (var (hash, placement) in plan.Additions)
            {
                var entity = Adding.NewEntity(hash, library.GetArchetype(hash), placement.Position, placement.Orientation);
                entity.SetPlacement(placement.Position, placement.Orientation, placement.Scale);
                added.Add(entity);
            }
        }
        History.Add(MergeEdit.Apply(library, plan, addTo, added, L($"Reprendre les changements de « {owner} » ({fileName})")));

        var parts = new List<string>();
        if (plan.Moves.Count > 0)
            parts.Add(L($"{plan.Moves.Count} déplacé(s)"));
        if (plan.Deletions.Count > 0)
            parts.Add(L($"{plan.Deletions.Count} supprimé(s)"));
        if (plan.Additions.Count > 0)
            parts.Add(L($"{plan.Additions.Count} ajouté(s) au YMAP du projet"));
        if (decided > 0)
            parts.Add(L($"{decided} conflit(s) réglé(s) à ta façon"));
        string text = L($"Changements de « {owner} » repris dans {fileName} : {string.Join(", ", parts)}.")
            + (conflicts.Count > 0 ? L($" {conflicts.Count} conflit(s) : ta version est gardée.") : "");
        Notify(text, conflicts.Count > 0);
        return (text, true, conflicts);
    }

    // The project's own map, where added objects go (created if needed); null, with a message, without a project.
    private MapData? ProjectMap(MapLibrary library)
    {
        if (Project is not { } project)
        {
            Notify(L("Ouvre ou crée d'abord un projet : les objets ajoutés vont dans le YMAP du projet."), warning: true);
            return null;
        }
        bool named = project.AddedMapName is not null;
        string file = project.AddedMapFile();
        if (!named)
            SaveProject();
        return library.FindCustomMap(file) ?? library.CreateCustomMap(file);
    }

    // Moves the camera in front of an object, at a distance suited to its size, keeping the viewing direction.
    public void FocusOn(MapEntity entity)
    {
        var center = entity.Position;
        float radius = 5f;
        if (ShownMaps?.GetArchetype(entity.ArchetypeHash) is { } archetype)
        {
            center = System.Numerics.Vector3.Transform((archetype.BoundsMin + archetype.BoundsMax) * 0.5f, entity.Transform);
            radius = System.Numerics.Vector3.Distance(archetype.BoundsMin, archetype.BoundsMax) * 0.5f * Math.Max(entity.Scale.X, entity.Scale.Z);
        }
        FocusOn(center, radius);
    }

    public void FocusOn(System.Numerics.Vector3 center, float radius)
    {
        float distance = Math.Clamp(radius * 2.5f, 6f, 3000f);
        Camera.Position = center - Camera.Forward * distance;
        Camera.LookAt(center);
    }

    public (System.Numerics.Vector3 Position, System.Numerics.Vector2? Facing)? Marker { get; set; }

    public const int BookmarkSlots = 9;

    // Camera bookmarks of the game shown, by slot (1 to 9).
    public IReadOnlyDictionary<int, Configuration.CameraSettings> CameraBookmarks =>
        Settings.CameraBookmarks.TryGetValue(ActiveGame, out var slots) ? slots : new Dictionary<int, Configuration.CameraSettings>();

    public void SaveCameraBookmark(int slot)
    {
        if (!Settings.CameraBookmarks.TryGetValue(ActiveGame, out var slots))
            Settings.CameraBookmarks[ActiveGame] = slots = [];
        slots[slot] = new Configuration.CameraSettings
        {
            X = Camera.Position.X,
            Y = Camera.Position.Y,
            Z = Camera.Position.Z,
            Yaw = Camera.Yaw,
            Pitch = Camera.Pitch,
        };
        SaveSettings();
        Notify(L($"Vue enregistrée dans le signet {slot} : Ctrl+{slot} pour y revenir."));
    }

    public void GoToCameraBookmark(int slot)
    {
        if (!CameraBookmarks.TryGetValue(slot, out var saved))
        {
            Notify(L($"Signet {slot} vide : Ctrl+Maj+{slot} enregistre la vue actuelle."), warning: true);
            return;
        }
        Camera.Position = new System.Numerics.Vector3(saved.X, saved.Y, saved.Z);
        Camera.Yaw = saved.Yaw;
        Camera.Pitch = saved.Pitch;
    }

    public void ForgetCameraBookmark(int slot)
    {
        if (Settings.CameraBookmarks.TryGetValue(ActiveGame, out var slots) && slots.Remove(slot))
            SaveSettings();
    }

    // Moves the camera above and behind a point (e.g. a position pasted from a FiveM script), looking down at it:
    // from behind facing if given (the heading of a vector4), otherwise in the current direction.
    public void LookFromAbove(System.Numerics.Vector3 target, System.Numerics.Vector2? facing = null)
    {
        var forward = Camera.Forward;
        var flat = facing ?? new System.Numerics.Vector2(forward.X, forward.Y);
        flat = flat.LengthSquared() > 1e-6f ? System.Numerics.Vector2.Normalize(flat) : System.Numerics.Vector2.UnitY;
        Camera.Position = target + new System.Numerics.Vector3(-flat.X * 18f, -flat.Y * 18f, 12f);
        Camera.LookAt(target);
    }

    // Changes made to the map, for undo / redo.
    public EditHistory History
    {
        get
        {
            if (_historyLibrary != World.Maps)
            {
                _history.Clear();
                _historyLibrary = World.Maps;
            }
            return _history;
        }
    }

    private readonly EditHistory _history = new();
    private MapLibrary? _historyLibrary;

    public void Undo() => UndoOrRedo(undo: true);

    public void Redo() => UndoOrRedo(undo: false);

    // Undoes or redoes changes until doneCount of them are done (History panel); not for an online guest.
    public void UndoTo(int doneCount)
    {
        if (Online.IsGuest)
            return;
        while (History.Count > doneCount && History.CanUndo)
            Undo();
        while (History.Count < doneCount && History.CanRedo)
            Redo();
    }

    // In an online session, a guest asks the host, which undoes the session's last change for everyone.
    private void UndoOrRedo(bool undo)
    {
        if (Online.IsGuest)
        {
            if (!(undo ? History.CanUndo : History.CanRedo))
                return;
            if (!Online.Session!.RequestUndo(undo))
                Notify(L("Patientez : la session se synchronise."), warning: true);
            return;
        }
        SelectAfterUndo(undo ? History.Undo() : History.Redo(), undone: undo);
    }

    internal void SelectAfterUndo(IEdit? edit, bool undone)
    {
        if (edit is IPathNodeGroupEdit groupEdit)
        {
            Select(null);
            if (edit is not PathNodeGroupDeleteEdit || undone)
                foreach (var node in groupEdit.Nodes)
                    TogglePathNode(node);
        }
        else if (edit is IPathNodeEdit nodeEdit)
        {
            Select(null);
            SelectedPathNode = edit is PathNodeDeleteEdit && !undone || edit is PathNodeAddEdit && undone ? null : nodeEdit.Node;
        }
        else if (edit is ScenarioEdit scenarioEdit)
        {
            Select(null);
            SelectedScenario = scenarioEdit.Point;
        }
        else if (edit is ScenarioAddEdit or ScenarioDeleteEdit)
        {
            Select(null);
            bool shown = edit is ScenarioAddEdit ? !undone : undone;
            SelectedScenario = shown ? (edit as ScenarioAddEdit)?.Point ?? ((ScenarioDeleteEdit)edit).Point : null;
        }
        else if (edit is OccluderBoxEdit boxEdit)
        {
            Select(null);
            SelectedOccluder = new OccluderSelection(boxEdit.File, OcclusionLayerPart.Boxes, boxEdit.Index);
        }
        else if (edit is ITimecycleEdit zoneEdit)
        {
            Select(null);
            var zone = new TimecycleSelection(zoneEdit.Map, zoneEdit.Index);
            SelectedTimecycle = zone.Zone is null ? null : zone;
        }
        else if (edit is ILodLightEdit lightEdit)
        {
            Select(null);
            SelectedLodLight = new LodLightSelection(lightEdit.Distant, lightEdit.Index, lightEdit.Lod);
        }
        else if (edit is ICarGeneratorEdit spotEdit)
        {
            // A spot deleted again (an addition undone, a deletion redone) leaves nothing selected.
            Select(null);
            var spot = new CarGeneratorSelection(spotEdit.Map, spotEdit.Index);
            SelectedCarGenerator = spot.Spot is null ? null : spot;
        }
        else if (edit is OccluderPresenceEdit presenceEdit)
        {
            Select(null);
            SelectedOccluder = presenceEdit.Occluders.FirstOrDefault(o => !o.File.IsDeleted(o.Kind, o.Index));
        }
        else if (edit is RoomEdit roomEdit)
            SelectRoom(new RoomSelection(roomEdit.Interior, roomEdit.Index));
        else if (edit is PortalEdit portalEdit)
            SelectPortal(new RoomSelection(portalEdit.Interior, portalEdit.Index));
        else if (edit is InteriorLayoutEdit layoutEdit)
        {
            // The room or portal is there again: selected; gone: its interior is.
            var place = new RoomSelection(layoutEdit.Interior, layoutEdit.Index);
            if (layoutEdit.Added == undone)
                Select(layoutEdit.Interior);
            else if (layoutEdit.IsPortal)
                SelectPortal(place);
            else
                SelectRoom(place);
        }
        else if (edit is CollisionMoveEdit collisionMove)
        {
            Tool = TransformTool.Collision;
            SelectCollision(collisionMove.Polygons, CollisionSelectMode.Replace);
        }
        else if (edit is CollisionEdit collisionEdit)
        {
            Tool = TransformTool.Collision;
            SelectCollision(collisionEdit.Polygons.Where(p => !CollisionEdits.IsRemoved(p.Path, p.Polygon)), CollisionSelectMode.Replace);
        }
        else if (edit is NavMeshFlagsEdit navMeshEdit)
        {
            Tool = TransformTool.NavMesh;
            SelectNavPolygons(navMeshEdit.Polygons, CollisionSelectMode.Replace);
        }
        else if (edit is { Selection.Count: > 0 })
            SelectAll(edit.Selection);
    }

    private void Apply(IEdit edit)
    {
        edit.Redo();
        History.Add(edit);
    }

    // Each game keeps its own layers: hiding the GTA V boxes does not hide those of Liberty City.
    private HashSet<string> HiddenLayers => IsOtherGame ? Settings.Gta4HiddenLayers : Settings.HiddenLayers;
    private HashSet<string> ShownLayers => IsOtherGame ? Settings.Gta4ShownLayers : Settings.ShownLayers;

    public bool IsLayerVisible(string layer) =>
        IsHiddenByDefault(layer) ? ShownLayers.Contains(layer) : !HiddenLayers.Contains(layer);

    // GTA IV: the 3D models are shown, the boxes of the objects only on demand.
    private bool IsHiddenByDefault(string layer) =>
        IsOtherGame && layer.StartsWith("Entity.", StringComparison.Ordinal)
        || layer.StartsWith(CollisionLayer.LayerPrefix, StringComparison.Ordinal) || layer.StartsWith(RoomLayer.LayerPrefix, StringComparison.Ordinal)
        || layer.StartsWith(OcclusionLayer.LayerPrefix, StringComparison.Ordinal) || layer == CarGeneratorLayer.LayerName
        || layer == TimecycleLayer.LayerName || layer == LodLightLayer.LayerName
        || layer == AudioZoneLayer.ZonesLayerName || layer == AudioZoneLayer.EmittersLayerName || layer == TrainTrackLayer.LayerName;

    public void SetLayerVisible(string layer, bool visible)
    {
        bool changed = IsHiddenByDefault(layer)
            ? visible ? ShownLayers.Add(layer) : ShownLayers.Remove(layer)
            : visible ? HiddenLayers.Remove(layer) : HiddenLayers.Add(layer);
        if (changed)
            SaveSettings();
    }

    public AppState(AppPaths paths, AppSettings settings)
    {
        Paths = paths;
        Settings = settings;
        World = new WorldLoader { UserNamesFile = Path.Combine(paths.DataDirectory, UserNamesFileName), LibraryFolder = LibraryFolder };
        Thumbnails = new World.LibraryThumbnails(Path.Combine(paths.DataDirectory, "vignettes"));
        Rdr = new RdrWorld(Path.Combine(paths.DataDirectory, "cache"));
        Online = new NodeRunner.App.Online.OnlineController(this);
        Backup = new AutoBackup(this);
    }

    // Rescue copy of the unsaved changes (data/secours).
    public AutoBackup Backup { get; }

    // NodeRunner Online: session with other computers on the same map.
    public NodeRunner.App.Online.OnlineController Online { get; }

    // Optional names file of the user, in the data folder (one name per line, as CodeWalker's strings.txt).
    public const string UserNamesFileName = "strings.txt";

    // Looks for every game (start-up). Later changes only look for the game they concern.
    public void RedetectGame()
    {
        foreach (var game in Enum.GetValues<OwnedGame>())
            Redetect(game);
    }

    // Games the user does not own are not even looked for; the others keep what was found for them.
    private void Redetect(OwnedGame game)
    {
        switch (game)
        {
            case OwnedGame.Gta5:
                var found = Owns(OwnedGame.Gta5) ? GameInstallLocator.CreateDefault().FindAll() : [];
                var manual = Owns(OwnedGame.Gta5) ? GameFolderValidator.TryCreate(Settings.GameFolder, L("Choix manuel")) : null;
                Game = manual
                       ?? found.FirstOrDefault(i => i.Edition == GameEdition.Legacy)
                       ?? found.FirstOrDefault();
                OtherInstallations = found
                    .Where(i => Game is null || !string.Equals(i.FolderPath, Game.FolderPath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                break;
            case OwnedGame.Gta4:
                Gta4Folder = Owns(OwnedGame.Gta4) ? Gta4InstallLocator.Resolve(Settings.Gta4Folder) ?? Gta4InstallLocator.Find() : null;
                break;
            case OwnedGame.RedDead:
                RdrFolder = Owns(OwnedGame.RedDead) ? RdrInstallLocator.Resolve(Settings.RdrFolder) ?? RdrInstallLocator.Find() : null;
                break;
            case OwnedGame.Manhunt2:
                Manhunt2Folder = Owns(OwnedGame.Manhunt2) ? Manhunt2InstallLocator.Resolve(Settings.Manhunt2Folder) ?? Manhunt2InstallLocator.Find() : null;
                break;
            case OwnedGame.Trilogy:
                if (Owns(OwnedGame.Trilogy))
                    RedetectClassicGames();
                else
                    ClassicFolders = new Dictionary<ClassicGame, string>();
                break;
        }
    }

    // True while the user has not said which games they own.
    public bool Owns(OwnedGame game) => Settings.OwnedGames is null || Settings.OwnedGames.Contains(game);

    // Folder used for the game, null when it is not owned or not found.
    public string? FolderOf(OwnedGame game) => game switch
    {
        OwnedGame.Gta5 => Game?.FolderPath,
        OwnedGame.Gta4 => Gta4Folder,
        OwnedGame.Trilogy => ClassicFolders.Count == 0 ? null
            : ClassicFolders.Count == 1 ? ClassicFolders.Values.First() : Settings.ClassicFolder ?? ClassicFolders.Values.First(),
        OwnedGame.RedDead => RdrFolder,
        _ => Manhunt2Folder,
    };

    // The games found on this computer, as offered when the user has never chosen.
    public HashSet<OwnedGame> FoundGames() => [.. Enum.GetValues<OwnedGame>().Where(g => FolderOf(g) is not null)];

    // Games found now, plus those the settings point to: a game on a drive missing today is still owned.
    public HashSet<OwnedGame> KnownGames()
    {
        var games = FoundGames();
        if (Settings.GameFolder is not null)
            games.Add(OwnedGame.Gta5);
        if (Settings.Gta4Folder is not null)
            games.Add(OwnedGame.Gta4);
        if (Settings.ClassicFolder is not null)
            games.Add(OwnedGame.Trilogy);
        if (Settings.RdrFolder is not null)
            games.Add(OwnedGame.RedDead);
        if (Settings.Manhunt2Folder is not null)
            games.Add(OwnedGame.Manhunt2);
        games.Add(Settings.LastGame.Owned());
        return games;
    }

    public void SetOwnedGames(IEnumerable<OwnedGame> games)
    {
        var before = Enum.GetValues<OwnedGame>().Where(Owns).ToHashSet();
        Settings.OwnedGames = [.. games];
        SaveSettings();
        foreach (var game in Enum.GetValues<OwnedGame>().Where(g => before.Contains(g) != Owns(g)))
            Redetect(game);
    }

    public void SetOwned(OwnedGame game, bool owned)
    {
        var games = Settings.OwnedGames ?? KnownGames();
        if (owned)
            games.Add(game);
        else
            games.Remove(game);
        SetOwnedGames(games);
    }

    // Folder chosen by hand; false when it does not hold the game. The game is then owned.
    public bool TrySetGameFolder(OwnedGame game, string folder)
    {
        switch (game)
        {
            case OwnedGame.Gta5:
                if (GameFolderValidator.TryCreate(folder, L("Choix manuel")) is not { } install)
                    return false;
                Settings.GameFolder = install.FolderPath;
                break;
            case OwnedGame.Gta4:
                if (Gta4InstallLocator.Resolve(folder) is not { } gta4)
                    return false;
                Settings.Gta4Folder = gta4;
                break;
            case OwnedGame.Trilogy:
                if (!ClassicInstallLocator.Games.Any(g => ClassicInstallLocator.Resolve(folder, g) is not null))
                    return false;
                Settings.ClassicFolder = Path.GetFullPath(folder.Trim().Trim('"'));
                break;
            case OwnedGame.RedDead:
                if (RdrInstallLocator.Resolve(folder) is not { } rdr)
                    return false;
                Settings.RdrFolder = rdr;
                break;
            default:
                if (Manhunt2InstallLocator.Resolve(folder) is not { } manhunt2)
                    return false;
                Settings.Manhunt2Folder = manhunt2;
                break;
        }
        Settings.OwnedGames?.Add(game);
        SaveSettings();
        Redetect(game);
        return true;
    }

    // Forgets the folder chosen by hand: the game is looked for again.
    public void ForgetGameFolder(OwnedGame game)
    {
        switch (game)
        {
            case OwnedGame.Gta5: Settings.GameFolder = null; break;
            case OwnedGame.Gta4: Settings.Gta4Folder = null; break;
            case OwnedGame.Trilogy: Settings.ClassicFolder = null; break;
            case OwnedGame.RedDead: Settings.RdrFolder = null; break;
            default: Settings.Manhunt2Folder = null; break;
        }
        SaveSettings();
        Redetect(game);
    }

    // The folder kept in the settings first; otherwise a search, whose result is kept (the parent folder when it holds
    // the games side by side), so the next start-ups do not search again.
    private void RedetectClassicGames()
    {
        var folders = new Dictionary<ClassicGame, string>();
        foreach (var game in ClassicInstallLocator.Games)
        {
            if (ClassicInstallLocator.Resolve(Settings.ClassicFolder, game) is { } kept)
                folders[game] = kept;
        }
        if (folders.Count == 0)
        {
            foreach (var game in ClassicInstallLocator.Games)
            {
                // A game found next to another one is looked for in the same parent folder first.
                string? found = folders.Values.Select(Path.GetDirectoryName).OfType<string>()
                    .Select(parent => ClassicInstallLocator.Resolve(parent, game)).FirstOrDefault(f => f is not null)
                    ?? ClassicInstallLocator.Find(game);
                if (found is not null)
                    folders[game] = found;
            }
            if (folders.Count > 0)
            {
                var parents = folders.Values.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                Settings.ClassicFolder = folders.Count > 1 && parents.Count == 1 ? parents[0] : folders.Values.First();
            }
        }
        ClassicFolders = folders;
    }

    public void UseInstallation(GameInstallation installation) => TrySetGameFolder(OwnedGame.Gta5, installation.FolderPath);

    // settings.json could not be read, or its damaged content could not be kept elsewhere: never written over.
    public bool KeepSettingsFile { get; init; }

    public void SaveSettings()
    {
        if (KeepSettingsFile)
            return;
        try
        {
            Settings.Save(Paths.SettingsFile);
        }
        catch (Exception)
        {
            // Not fatal: settings simply won't persist this time.
        }
    }
}

public enum CollisionSelectMode
{
    Replace,
    Add,
    Toggle,
}

// Tools of the 3D view (floating bar, keys 1 to 5).
public enum TransformTool
{
    Select,
    Move,
    Rotate,
    Scale,
    Collision,
    NavMesh,
    Grass,
    Water,
}

internal enum LibraryAction { None, AddFolder, AddZip, ChooseFolder, Default, Reload }

// Undoable: the change the notice reports, offered to undo while it is still the history's last one.
internal sealed record AppNotice(string Text, bool IsWarning, DateTime Time, IEdit? Undoable);
