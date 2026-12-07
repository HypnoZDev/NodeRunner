using System.IO.Compression;
using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.App.World;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.App.Online;

// NodeRunner Online on this computer: creating or joining a session, and the session's link with the open project.
internal sealed class OnlineController(AppState state) : IOnlineDocument
{
    private EditCodecs? _codecs;
    private Data.Maps.MapLibrary? _waitingFor;
    private bool _preparing;
    private bool _openingSnapshot;

    public OnlineSession? Session { get; private set; }

    public bool IsActive => Session is { IsOver: false } || _preparing;
    public bool IsHost => IsActive && (_preparing || Session!.Role == SessionRole.Host);
    public bool IsGuest => Session is { IsOver: false, Role: SessionRole.Guest };
    public bool IsPreparing => _preparing;

    // The project open before joining, to go back to it.
    public string? PreviousProject { get; private set; }

    public string? LastError { get; private set; }

    public string Name
    {
        get => state.Settings.OnlineName is { Length: > 0 } name ? name : Environment.UserName;
        set
        {
            state.Settings.OnlineName = value;
            state.SaveSettings();
        }
    }

    public static string Version => Program.Version;

    public const string DefaultRelay = "wss://noderunner-relay.insiderockstar.workers.dev";

    // The relay: NODERUNNER_RELAY, then settings.json, then NodeRunner's own.
    public string RelayUrl =>
        Environment.GetEnvironmentVariable("NODERUNNER_RELAY") is { Length: > 0 } env ? env
        : state.Settings.OnlineRelay is { Length: > 0 } set ? set
        : DefaultRelay;

    private bool _local;

    // --- IOnlineDocument ---

    public EditCodecs Codecs => _codecs ??= OnlineEdits.Create(state.World, () => state.OccluderFileName);

    public EditHistory History => state.History;

    public EditContext? Context => state.World is { Maps: { } maps, IsBusy: false } world
        ? new EditContext { Library = maps, Paths = world.PathNetwork, Collisions = state.CollisionEdits, NavMeshes = state.NavMeshEdits, Grass = state.GrassEdits, Water = state.WaterEdits, Trains = state.TrainEdits, Audio = state.AudioEdits, Scenarios = world.Scenarios }
        : null;

    public bool IsReady => state.World is { Maps: { } maps, IsBusy: false } && maps != _waitingFor;

    // The game's own files (the project and the library props it uses are sent with it).
    public string Fingerprint => state.World.Maps is { } maps ? maps.ContentFingerprint() : "";

    // Limits of the host's project once extracted (it travels as one message of at most Connection.MaxFrame).
    private const long MaxProjectBytes = 8L << 30;
    private const int MaxProjectFiles = 100_000;

    // The compressed project sent to each guest, with room left in its message (Connection.MaxFrame, 1 GB) for the
    // edits made meanwhile.
    private const int MaxProjectZip = 768 << 20;

    // The host's project, extracted on a background task (the interface keeps drawing, leaving the session stops it);
    // the map loads once it is in place.
    private Task<SnapshotFolders.Swap>? _receiving;
    private CancellationTokenSource? _receivingCancel;
    private string _receivingFolder = "";

    public void OpenSnapshot(SessionSnapshot snapshot)
    {
        _receivingCancel?.Cancel();
        string online = Path.Combine(state.ProjectsFolder, "Online");
        string name = MapProject.ToFolderName(snapshot.ProjectName);
        _receivingFolder = Path.Combine(online, name);
        _waitingFor = state.World.Maps;
        var cancel = new CancellationTokenSource();
        _receivingCancel = cancel;
        var previous = _receiving;
        _receiving = Task.Run(async () =>
        {
            // A reception started earlier (the host sent the session again) finishes or stops first.
            if (previous is not null)
            {
                try
                {
                    SnapshotFolders.Restore(await previous.ConfigureAwait(false));
                }
                catch (Exception)
                {
                    // Stopped or failed: nothing in place.
                }
            }
            return SnapshotFolders.Put(online, name, snapshot.ProjectZip, MaxProjectBytes, MaxProjectFiles, cancel: cancel.Token);
        });
    }

    private void FinishReceiving()
    {
        if (_receiving is not { IsCompleted: true } task)
            return;
        _receiving = null;
        bool stopped = _receivingCancel?.IsCancellationRequested ?? true;
        _receivingCancel?.Dispose();
        _receivingCancel = null;
        if (task.IsFaulted || task.IsCanceled)
        {
            if (!stopped && task.Exception?.InnerException is { } ex and not OperationCanceledException)
                Session?.End(L($"Impossible d'écrire le projet de l'hôte ({_receivingFolder}) : {ex.Message}"));
            return;
        }
        var swap = task.Result;
        if (stopped || !IsGuest)
        {
            // Left meanwhile: nothing was opened, the earlier copy goes back.
            SnapshotFolders.Restore(swap);
            return;
        }
        _openingSnapshot = true;
        string? error = state.OpenProject(swap.Folder);
        _openingSnapshot = false;
        if (error is null)
        {
            SnapshotFolders.Done(swap);
            return;
        }
        // The copy of an earlier session stays usable.
        string? kept = SnapshotFolders.Restore(swap);
        Session?.End(L($"Projet de l'hôte illisible : {error}") + (kept is null ? "" : " " + kept));
    }

    public void Applied(IEdit edit, string author, SessionAction action)
    {
        if (author == Session?.Name)
        {
            state.SelectAfterUndo(edit, action == SessionAction.Undo);
            return;
        }
        state.Notify(action switch
        {
            SessionAction.Undo => L($"{author} a annulé : {edit.Description}"),
            SessionAction.Redo => L($"{author} a rétabli : {edit.Description}"),
            _ => $"{author} : {edit.Description}",
        });
    }

    public void Notify(string text, bool warning = false) => state.Notify(text, warning);

    // --- Starting and ending ---

    // A session sharing the open project: its changes are saved, then the map is loaded again from the project's
    // files, which every guest receives.
    // local: on this network only, joined by address (no relay).
    public void Host(bool local = false)
    {
        LastError = null;
        _local = local;
        if (IsActive)
            return;
        if (state.Project is not { } project)
        {
            LastError = L("Ouvrez ou créez d'abord un projet : la session partage le projet ouvert.");
            return;
        }
        if (state.ExtraProjects.Count > 0)
        {
            LastError = L("La session partage un seul projet : retirez d'abord de la vue les autres projets ouverts (menu Fichier).");
            return;
        }
        if (state.World is not { Maps: not null, IsBusy: false })
        {
            LastError = L("Attendez la fin du chargement de la carte.");
            return;
        }
        if (state.PendingSaveCount > 0 || state.OccludersPending)
        {
            state.SaveMaps();
            if (state.LastSave is { Success: false } failed)
            {
                LastError = failed.Text;
                return;
            }
        }
        _preparing = true;
        _waitingFor = state.World.Maps;
        _openingSnapshot = true;
        string? error = state.OpenProject(project.Folder);
        _openingSnapshot = false;
        if (error is not null)
        {
            _preparing = false;
            LastError = error;
        }
    }

    // The project packed on a background task, within MaxProjectZip from the first bytes written; leaving stops it.
    private Task<byte[]>? _packing;
    private CancellationTokenSource? _packingCancel;
    private long _packTotal;
    private long _packDone;

    // 0 to 1 while the project is being packed for the guests.
    public float PackingProgress => _packing is null || _packTotal == 0 ? 0f : Math.Clamp((float)Interlocked.Read(ref _packDone) / _packTotal, 0f, 1f);

    private void StartPacking()
    {
        var project = state.Project!;
        try
        {
            _shippedTypes = LibraryFileSaver.PlacedTypes(state.World);
            _typesCheckedAt = -1;
            var files = ProjectFiles(project);
            _packTotal = files.Sum(f => new FileInfo(f.Disk).Length);
            _packDone = 0;
            var cancel = new CancellationTokenSource();
            _packingCancel = cancel;
            _packing = Task.Run(() => PackProject(files, cancel.Token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _preparing = false;
            LastError = L($"Impossible d'ouvrir la session : {ex.Message}");
        }
    }

    private void FinishHosting()
    {
        if (_packing is not { IsCompleted: true } task)
            return;
        _packing = null;
        bool stopped = _packingCancel?.IsCancellationRequested ?? true;
        _packingCancel?.Dispose();
        _packingCancel = null;
        _preparing = false;
        var project = state.Project!;
        if (stopped || task.IsCanceled)
            return;
        if (task.Exception?.InnerException is { } ex)
        {
            LastError = ex is ProjectTooBigException
                ? L($"Projet trop gros pour l'Online : plus de {MaxProjectZip >> 20} Mo une fois compressé. Retirez les fichiers inutiles du dossier du projet.")
                : L($"Impossible d'ouvrir la session : {ex.Message}");
            return;
        }
        try
        {
            var snapshot = new SessionSnapshot(project.Name, task.Result, Fingerprint);
            if (_local)
            {
                Session = OnlineSession.Host(this, Name, Version, snapshot);
                state.Notify(L($"Session ouverte : donnez votre adresse à vos collègues (port {Session.Port})."));
            }
            else
            {
                Session = OnlineSession.HostOnRelay(this, Name, Version, snapshot, RelayUrl);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            LastError = L($"Impossible d'ouvrir la session : {failure.Message}");
        }
    }

    private sealed class ProjectTooBigException() : IOException("too big");

    // A memory stream that refuses to grow past the budget.
    private sealed class BudgetStream(long budget) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > budget)
                throw new ProjectTooBigException();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > budget)
                throw new ProjectTooBigException();
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (Length + 1 > budget)
                throw new ProjectTooBigException();
            base.WriteByte(value);
        }
    }

    // The project's files for the guests, without those locked by FiveM (never shared), with the library props its maps
    // use (in "stream", where the guest's copy loads them; a file of the project wins over one of the library).
    private List<(string Entry, string Disk)> ProjectFiles(MapProject project)
    {
        var files = new List<(string Entry, string Disk)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(project.Folder, "*", SearchOption.AllDirectories))
        {
            if (Data.FileSystem.ProtectedFile.IsProtected(file))
                continue;
            string entry = Path.GetRelativePath(project.Folder, file).Replace('\\', '/');
            if (names.Add(entry))
                files.Add((entry, file));
        }
        foreach (var (name, disk) in LibraryFileSaver.Needed(state.World, LibraryFileSaver.PlacedTypes(state.World)))
        {
            string entry = $"{FiveMResource.StreamFolderName}/{name}";
            if (names.Add(entry))
                files.Add((entry, disk));
        }
        return files;
    }

    private byte[] PackProject(List<(string Entry, string Disk)> files, CancellationToken cancel)
    {
        using var buffer = new BudgetStream(MaxProjectZip);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entry, disk) in files)
            {
                cancel.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(disk, entry, CompressionLevel.Fastest);
                Interlocked.Add(ref _packDone, new FileInfo(disk).Length);
            }
        }
        return buffer.ToArray();
    }

    // --- Library props placed during the session ---

    private HashSet<uint> _shippedTypes = [];
    private int _typesCheckedAt = -1;
    private DateTime _typesCheckedTime;

    // Guest: a type of its own prop library cannot be placed (the host could neither show it nor export it). The props
    // the host sent come with the project, not from the library.
    public string? BlocksType(uint archetypeHash) =>
        IsGuest && state.World.Maps?.GetArchetypeFile(archetypeHash) is { } file && Data.FileSystem.GameContent.IsLibraryFile(file)
            ? L("Session Online : ce prop vient de votre bibliothèque, l'hôte ne l'a pas. Seul l'hôte peut placer les props de sa bibliothèque.")
            : null;

    // Host: library props placed since the project was sent are added to it; the guests load the map again with them.
    private void ShipNewLibraryTypes()
    {
        if (Session is not { Role: SessionRole.Host, IsOver: false } session || session.ChangeCount == _typesCheckedAt
            || DateTime.UtcNow - _typesCheckedTime < TimeSpan.FromSeconds(1.5) || state.World is not { Maps: not null, IsBusy: false })
            return;
        _typesCheckedAt = session.ChangeCount;
        _typesCheckedTime = DateTime.UtcNow;
        var placed = LibraryFileSaver.PlacedTypes(state.World);
        placed.ExceptWith(_shippedTypes);
        if (placed.Count == 0)
            return;
        _shippedTypes.UnionWith(placed);
        var files = LibraryFileSaver.Needed(state.World, placed)
            .Select(f => ($"{FiveMResource.StreamFolderName}/{f.Name}", f.Disk)).ToList();
        if (files.Count > 0)
            session.AddToProject(files, L("nouveaux props de la bibliothèque de l'hôte"));
    }

    public void Join(string address)
    {
        LastError = null;
        if (IsActive)
            return;
        if (string.IsNullOrWhiteSpace(address))
        {
            LastError = L("Entrez le code de la session (NRS-XXXX) ou l'adresse de l'hôte.");
            return;
        }
        // The guest's own work is kept: saved in its project, or the join is refused.
        if (state.PendingSaveCount > 0 || state.OccludersPending)
        {
            if (state.Project is null)
            {
                LastError = L("Vous avez des modifications non enregistrées : enregistrez-les dans un projet (Ctrl+S) avant de rejoindre.");
                return;
            }
            state.SaveMaps();
            if (state.LastSave is { Success: false } failed)
            {
                LastError = failed.Text;
                return;
            }
        }
        state.Settings.OnlineAddress = address.Trim();
        state.SaveSettings();
        PreviousProject = state.Project?.Folder;
        Session = OnlineSession.Join(this, Name, Version, address, RelayUrl);
    }

    public void Leave()
    {
        Session?.End(IsHost ? L("Session terminée.") : L("Vous avez quitté la session."));
        _preparing = false;
        _packingCancel?.Cancel();
        _receivingCancel?.Cancel();
    }

    public void BackToPreviousProject()
    {
        if (IsActive)
            return;
        if (PreviousProject is { } folder)
            LastError = state.OpenProject(folder);
        else
            state.CloseProject();
        PreviousProject = null;
    }

    // Changing project or map would leave the others: not during a session (except to open the session's project).
    public string? Blocks()
    {
        if (_openingSnapshot || !IsActive)
            return null;
        return L("Pas pendant une session Online : quittez-la d'abord (bouton Online).");
    }

    // Every frame.
    public void Update()
    {
        if (_preparing && IsReady && _packing is null)
            StartPacking();
        FinishHosting();
        FinishReceiving();
        if (Session is { IsOver: true } && _receivingCancel is { } receiving)
            receiving.Cancel();
        string? code = Session?.Code;
        Session?.Update();
        if (Session is { Role: SessionRole.Host, IsOver: false, Code: { } newCode } && code is null)
            state.Notify(L($"Session ouverte : donnez le code {newCode} à vos collègues."));
        UpdatePresence();
        UpdateCameras();
        ShipNewLibraryTypes();
    }

    // --- Cameras of the others ---

    public sealed record PeerCamera(string Name, Vector4 Color, Vector3 Position, float Yaw, float Pitch);

    // Few messages: every relay message wakes the session's room, and the relay's daily quota is shared by everyone.
    // The others' cameras glide between two positions, so the low rate does not show.
    private static readonly TimeSpan CameraInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CameraRefresh = TimeSpan.FromSeconds(60);
    private const float CameraGlide = 6f; // per second
    private const float CameraJump = 300f; // farther than this: no glide
    private DateTime _cameraSent;
    private (Vector3 Position, float Yaw, float Pitch) _cameraShared;
    private object? _cameraParticipants;
    private List<PeerCamera> _peerCameras = [];
    private readonly Dictionary<string, (Vector3 Position, float Yaw, float Pitch)> _cameraShown = [];
    private readonly System.Diagnostics.Stopwatch _cameraClock = System.Diagnostics.Stopwatch.StartNew();

    public IReadOnlyList<PeerCamera> PeerCameras => _peerCameras;

    private void UpdateCameras()
    {
        if (Session is not { IsOver: false, IsLoading: false } session)
        {
            _peerCameras = [];
            _cameraShown.Clear();
            _cameraParticipants = null;
            return;
        }
        var camera = state.Camera;
        var now = DateTime.UtcNow;
        bool moved = Vector3.DistanceSquared(camera.Position, _cameraShared.Position) > 0.01f
            || MathF.Abs(camera.Yaw - _cameraShared.Yaw) > 0.01f || MathF.Abs(camera.Pitch - _cameraShared.Pitch) > 0.01f;
        // Sent again when someone arrives (they would not know where we are) and now and then.
        bool due = moved && now - _cameraSent >= CameraInterval
            || _cameraParticipants != session.Participants || now - _cameraSent >= CameraRefresh;
        if (due)
        {
            _cameraSent = now;
            _cameraShared = (camera.Position, camera.Yaw, camera.Pitch);
            _cameraParticipants = session.Participants;
            var data = new byte[20];
            BitConverter.TryWriteBytes(data.AsSpan(0), camera.Position.X);
            BitConverter.TryWriteBytes(data.AsSpan(4), camera.Position.Y);
            BitConverter.TryWriteBytes(data.AsSpan(8), camera.Position.Z);
            BitConverter.TryWriteBytes(data.AsSpan(12), camera.Yaw);
            BitConverter.TryWriteBytes(data.AsSpan(16), camera.Pitch);
            session.ShareCamera(data);
        }

        float elapsed = (float)_cameraClock.Elapsed.TotalSeconds;
        _cameraClock.Restart();
        float glide = 1f - MathF.Exp(-CameraGlide * MathF.Min(elapsed, 1f));
        var participants = session.Participants;
        var cameras = new List<PeerCamera>();
        foreach (var (name, data) in session.Cameras)
        {
            int index = IndexOf(participants, name);
            if (name == session.Name || index < 0 || data.Length < 20)
                continue;
            var position = new Vector3(BitConverter.ToSingle(data, 0), BitConverter.ToSingle(data, 4), BitConverter.ToSingle(data, 8));
            float yaw = BitConverter.ToSingle(data, 12), pitch = BitConverter.ToSingle(data, 16);
            if (!float.IsFinite(position.X + position.Y + position.Z + yaw + pitch))
                continue;
            if (_cameraShown.TryGetValue(name, out var shown) && Vector3.Distance(shown.Position, position) < CameraJump)
            {
                position = Vector3.Lerp(shown.Position, position, glide);
                yaw = shown.Yaw + Angle(yaw - shown.Yaw) * glide;
                pitch = shown.Pitch + (pitch - shown.Pitch) * glide;
            }
            _cameraShown[name] = (position, yaw, pitch);
            cameras.Add(new PeerCamera(name, ColorOf(index), position, yaw, pitch));
        }
        if (_cameraShown.Count > cameras.Count)
            foreach (var name in _cameraShown.Keys.Where(n => !cameras.Exists(c => c.Name == n)).ToList())
                _cameraShown.Remove(name);
        _peerCameras = cameras;
    }

    // The same angle between -pi and pi (the shortest way round).
    private static float Angle(float radians) => MathF.IEEERemainder(radians, MathF.Tau);

    // Puts this computer's camera where the participant's is.
    public void GoToCamera(string name)
    {
        if (_peerCameras.Find(c => c.Name == name) is not { } peer)
        {
            state.Notify(L($"La caméra de {name} n'est pas encore connue."), warning: true);
            return;
        }
        state.Camera.Yaw = peer.Yaw;
        state.Camera.Pitch = peer.Pitch;
        // A little behind: their camera stays in sight.
        state.Camera.Position = peer.Position - state.Camera.Forward * 4f;
    }

    // --- Presence: what the others have selected ---

    // Another participant's selection, in its color (the same on every computer: its place in the participant list).
    public sealed record Peer(string Name, Vector4 Color, IReadOnlyList<MapEntity> Entities, (Vector3 Center, float Radius, string What)? Item);

    private static readonly Vector4[] PeerColors =
    [
        new(0.20f, 0.85f, 0.75f, 1f),
        new(1.00f, 0.40f, 0.65f, 1f),
        new(0.55f, 0.90f, 0.25f, 1f),
        new(0.72f, 0.52f, 1.00f, 1f),
        new(0.35f, 0.78f, 1.00f, 1f),
    ];

    public static Vector4 ColorOf(int participant) => PeerColors[participant % PeerColors.Length];

    private List<MapEntity> _shared = [];
    private byte[]? _sharedItem;
    private readonly Dictionary<string, string> _itemLocks = [];
    private OnlineSession? _sharedWith;
    private List<Peer> _peers = [];
    private readonly Dictionary<MapEntity, string> _locks = new(ReferenceEqualityComparer.Instance);
    private (OnlineSession?, int, int, object?, MapLibrary?) _peersFrom;

    public IReadOnlyList<Peer> Peers => _peers;

    // The participant who has this object selected (null: free, or selected here).
    public string? LockedBy(MapEntity entity) => _locks.Count > 0 && _locks.TryGetValue(entity, out var name) ? name : null;

    // The same for another element (SelectedItem), given as a function so nothing is written outside a session.
    public string? LockedBy(Func<byte[]?> item) =>
        _itemLocks.Count > 0 && item() is { Length: > 0 } bytes && _itemLocks.TryGetValue(Convert.ToHexString(bytes), out var name) ? name : null;

    private void UpdatePresence()
    {
        if (Session is not { IsOver: false, IsLoading: false } session || state.World is not { Maps: { } library, IsBusy: false }
            || Context is not { } context)
        {
            if (_peers.Count > 0 || _locks.Count > 0 || _itemLocks.Count > 0)
            {
                _peers = [];
                _locks.Clear();
                _itemLocks.Clear();
            }
            _sharedWith = null;
            return;
        }

        var selected = state.SelectedEntities;
        var item = SelectedItem.Of(state);
        if (_sharedWith != session || !selected.SequenceEqual(_shared, ReferenceEqualityComparer.Instance)
            || !(item ?? []).AsSpan().SequenceEqual(_sharedItem ?? []))
        {
            _shared = [.. selected];
            _sharedItem = item;
            _sharedWith = session;
            session.ShareSelection(SelectionCodec.Encode(library, _shared, item));
        }

        var from = (session, session.PresenceVersion, session.ChangeCount, (object)session.Participants, library);
        if (from == _peersFrom)
            return;
        _peersFrom = from;
        _peers = [];
        _locks.Clear();
        _itemLocks.Clear();
        var participants = session.Participants;
        foreach (var (name, data) in session.Presence)
        {
            int index = IndexOf(participants, name);
            if (name == session.Name || index < 0)
                continue;
            var entities = SelectionCodec.Decode(data, context);
            var theirs = SelectionCodec.DecodeItem(data);
            var located = theirs is null ? null : SelectedItem.Locate(theirs, state);
            if (theirs is not null)
                _itemLocks.TryAdd(Convert.ToHexString(theirs), name);
            if (entities.Count == 0 && located is null)
                continue;
            _peers.Add(new Peer(name, ColorOf(index), entities, located));
            foreach (var entity in entities)
                _locks.TryAdd(entity, name);
        }
        _peers.Sort((a, b) => IndexOf(participants, a.Name).CompareTo(IndexOf(participants, b.Name)));

        // Both took the same object at the same moment: the one higher in the list keeps it.
        int me = IndexOf(participants, session.Name);
        var lost = selected.Where(e => LockedBy(e) is { } other && IndexOf(participants, other) < me).ToList();
        if (lost.Count > 0)
        {
            state.Deselect(lost);
            state.Notify(L($"{LockedBy(lost[0])} a sélectionné cet objet en même temps que vous : il lui revient."), warning: true);
        }
        if (item is not null && _itemLocks.TryGetValue(Convert.ToHexString(item), out var holder) && IndexOf(participants, holder) < me)
        {
            state.Select(null);
            state.Notify(L($"{holder} a sélectionné cet élément en même temps que vous : il lui revient."), warning: true);
        }
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] == name)
                return i;
        }
        return -1;
    }
}
