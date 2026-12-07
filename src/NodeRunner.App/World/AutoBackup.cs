using System.Security.Cryptography;
using System.Text;
using NodeRunner.Data.FileSystem;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.App.World;

// Rescue copy of the unsaved changes: every few minutes, the changes made since the last save are written (as the
// messages an online session sends) to data/secours, never into the project. After a crash, the next load of the same
// project and map offers to replay them.
internal sealed class AutoBackup
{
    private const string Magic = "NRBK";
    private const int Format = 1;

    private readonly AppState _state;
    private EditCodecs? _codecs;
    private readonly Dictionary<IEdit, byte[]?> _messages = new(ReferenceEqualityComparer.Instance);
    private int _version;
    private int _writtenVersion = -1;
    private string? _writtenFile;
    private double _lastWrite;
    private object? _checkedMaps;

    public AutoBackup(AppState state)
    {
        _state = state;
        state.History.Added += OnChanged;
        state.History.Undone += _ => _version++;
        state.History.Redone += _ => _version++;
    }

    // A copy found for the map just loaded, waiting for the user's answer.
    public Recovery? Found { get; private set; }

    // Messages: the changes to replay; or Snapshot: the files Ctrl+S would have written (when the changes since the last
    // save could not be replayed one by one: saved changes undone...).
    public sealed record Recovery(string File, DateTime Date, IReadOnlyList<byte[]> Messages, IReadOnlyList<string> Descriptions,
        FileBatch? Snapshot = null)
    {
        public int Count => Snapshot is { } snapshot ? snapshot.Count : Messages.Count;
    }

    private EditCodecs Codecs => _codecs ??= OnlineEdits.Create(_state.World, () => _state.OccluderFileName);

    private void OnChanged(IEdit edit)
    {
        _version++;
        if (!Codecs.CanShare(edit) || _state.World.Maps is not { } maps)
            return;
        try
        {
            _messages[edit] = Codecs.Encode(edit, maps);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            _messages[edit] = null; // No rescue copy until the next save.
        }
    }

    // Called once per frame.
    public void Update(double now)
    {
        var world = _state.World;
        if (world.Maps is not { } maps || world.IsBusy || _state.Online.IsGuest)
            return;
        if (!ReferenceEquals(maps, _checkedMaps))
        {
            _checkedMaps = maps;
            _messages.Keys.Where(e => !_state.History.All.Contains(e)).ToList().ForEach(e => _messages.Remove(e));
            _writtenFile = null;
            _writtenVersion = -1;
            _loadKey = Key; // Before any change (added objects change the counts).
            _snapshotKey = SnapshotKey;
            Found = _state.History.Count == 0 ? Read(FilePath()) ?? ReadSnapshot(FilePath()) : null;
            return;
        }

        float minutes = _state.Settings.BackupMinutes;
        if (Found is not null || minutes <= 0f)
            return;
        if (!_state.History.HasUnsavedChanges)
        {
            if (_writtenFile is not null)
                Discard();
            return;
        }
        if (_version == _writtenVersion || now - _lastWrite < minutes * 60.0)
            return;
        _lastWrite = now;
        switch (Write())
        {
            case WriteResult.Written:
                _writtenVersion = _version;
                _failedVersion = -1;
                break;
            case WriteResult.Impossible:
                // Not retried before the next change; the copy written before, if any, stays (its date is shown).
                _writtenVersion = _version;
                break;
            default:
                // Disk unavailable for a moment: tried again soon, without waiting for another change.
                _lastWrite = now - minutes * 60.0 + RetrySeconds;
                _failedVersion = _version;
                break;
        }
    }

    // Before a forced restart (graphics card lost) whose save failed: the copy is written at once.
    public void WriteNow()
    {
        if (_state.World.Maps is not null && !_state.Online.IsGuest && _state.History.HasUnsavedChanges && Write() == WriteResult.Written)
            _writtenVersion = _version;
    }

    internal enum WriteResult { Written, Impossible, Failed }

    private const double RetrySeconds = 30.0;
    private int _failedVersion = -1;

    // The changes are saved or given up: the copy goes.
    public void Discard()
    {
        string file = _writtenFile ?? FilePath();
        _writtenFile = null;
        _writtenVersion = -1;
        try
        {
            if (File.Exists(file))
                File.Delete(file);
            FileBatch.Remove(SnapshotFolder(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Replays the found changes; returns how many were applied. A copy of whole files is put into the project instead
    // (the files it replaces are kept in data/secours), then the map is loaded again.
    public int Restore()
    {
        if (Found is not { } found || _state.World.Maps is not { } maps)
            return 0;
        Found = null;
        if (found.Snapshot is { } snapshot)
        {
            try
            {
                snapshot.Commit(keepPrevious: Path.ChangeExtension(found.File, null) + "-avant-reprise-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.ErrorLog.Add(L("Copie de secours"), L($"Fichiers non remis dans le projet : {ex.Message}"));
                return 0;
            }
            _writtenFile = found.File;
            Discard();
            _state.World.RequestMapReload();
            return found.Count;
        }
        var context = new EditContext { Library = maps, Paths = _state.World.PathNetwork, Collisions = _state.CollisionEdits, NavMeshes = _state.NavMeshEdits, Grass = _state.GrassEdits, Water = _state.WaterEdits, Trains = _state.TrainEdits, Audio = _state.AudioEdits, Scenarios = _state.World.Scenarios };
        int applied = 0;
        foreach (var message in found.Messages)
        {
            try
            {
                _state.History.Add(Codecs.Apply(message, context));
                applied++;
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException or EndOfStreamException or NotSupportedException)
            {
                Diagnostics.ErrorLog.Add(L("Copie de secours"), L($"Modification {applied + 1} non reprise : {ex.Message}"));
                break;
            }
        }
        _writtenFile = found.File;
        return applied;
    }

    public void Decline()
    {
        Found = null;
        Discard();
    }

    // --- File ---

    private string FilePath()
    {
        string name = "sans-projet";
        if (_state.Project is { } project)
        {
            string folder = Path.GetFullPath(project.Folder).TrimEnd('\\').ToLowerInvariant();
            name = $"{MapProject.ToFolderName(project.Name)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)))[..8]}";
        }
        return Path.Combine(_state.Paths.DataDirectory, "secours", name + ".nrsecours");
    }

    // Same map, same DLC, same kinds of edits: the messages can be replayed.
    private string _loadKey = "";

    private string Key => $"{_state.Settings.MapVersion}|{_state.Settings.LastDlcPack}|{_state.Online.Fingerprint}|{Codecs.Signature}";

    private string _snapshotKey = "";

    // Same map and DLC: the files of a snapshot fit the project (the edit formats do not matter there).
    private string SnapshotKey => $"{_state.Settings.MapVersion}|{_state.Settings.LastDlcPack}|{_state.Online.Fingerprint}";

    private static string SnapshotFolder(string file) => file + "-fichiers";

    // The changes since the last save, to replay one by one on the saved project; null when they cannot be (a saved
    // change was undone, or one has no message), the rescue copy then keeps whole files.
    internal static List<(string Description, byte[] Data)>? Replayable(IReadOnlyList<IEdit> done, IEdit? savedTop,
        IReadOnlyDictionary<IEdit, byte[]?> messages, Func<IEdit, bool> canShare)
    {
        int start = 0;
        if (savedTop is not null)
        {
            start = IndexOf(done, savedTop) + 1;
            if (start == 0)
                return null; // Saved changes were undone: their opposite cannot be replayed.
        }
        var list = new List<(string Description, byte[] Data)>();
        for (int i = start; i < done.Count; i++)
        {
            if (!messages.TryGetValue(done[i], out var message))
            {
                if (canShare(done[i]))
                    return null;
                continue; // View only (LocalEdit).
            }
            if (message is null)
                return null; // A change whose message could not be made.
            list.Add((done[i].Description, message));
        }
        return list;
    }

    private WriteResult Write()
    {
        var history = _state.History;
        if (Replayable(history.Done, history.SavedTop, _messages, Codecs.CanShare) is not { } messages)
            return WriteSnapshot();
        if (messages.Count == 0)
        {
            Discard();
            return WriteResult.Written;
        }

        string file = FilePath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temporary = file + ".tmp";
            using (var stream = File.Create(temporary))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(Format);
                writer.Write(_loadKey);
                writer.Write(DateTime.Now.ToBinary());
                writer.Write(messages.Count);
                foreach (var (description, data) in messages)
                {
                    writer.Write(description);
                    writer.Write(data.Length);
                    writer.Write(data);
                }
            }
            File.Move(temporary, file, overwrite: true);
            _writtenFile = file;
            FileBatch.Remove(SnapshotFolder(file)); // An older copy of whole files no longer describes the changes.
            return WriteResult.Written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_failedVersion != _version)
                Diagnostics.ErrorLog.Add(L("Copie de secours"), L($"Écriture impossible ({file}) : {ex.Message}"));
            return WriteResult.Failed;
        }
    }

    // The files Ctrl+S would write, kept in data/secours (never in the project).
    private WriteResult WriteSnapshot()
    {
        string file = FilePath();
        string work = Path.Combine(Path.GetDirectoryName(file)!, "travail-" + Guid.NewGuid().ToString("N"));
        try
        {
            var report = new MapFileSaver.Report([], []);
            FileBatch? batch;
            try
            {
                batch = _state.PlanRescue(work, report);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not IOException and not UnauthorizedAccessException)
            {
                report.Errors.Add(ex.Message);
                batch = null;
            }
            if (batch is null)
            {
                if (_failedVersion != _version && report.Errors.Count > 0)
                    Diagnostics.ErrorLog.Add(L("Copie de secours"), L($"Copie impossible : {string.Join(" ; ", report.Errors)}"));
                _failedVersion = _version;
                return WriteResult.Impossible;
            }
            if (batch.Count == 0)
            {
                Discard();
                return WriteResult.Written;
            }
            batch.Store(SnapshotFolder(file), $"{DateTime.Now.ToBinary()}|{_snapshotKey}");
            if (File.Exists(file))
                File.Delete(file); // The changes copied before: superseded.
            _writtenFile = file;
            return WriteResult.Written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_failedVersion != _version)
                Diagnostics.ErrorLog.Add(L("Copie de secours"), L($"Écriture impossible ({file}) : {ex.Message}"));
            return WriteResult.Failed;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private Recovery? ReadSnapshot(string file)
    {
        string folder = SnapshotFolder(file);
        try
        {
            if (!FileBatch.Exists(folder))
                return null;
            var batch = FileBatch.Load(folder, out string header);
            int bar = header.IndexOf('|');
            if (batch is null || bar < 0 || header[(bar + 1)..] != _snapshotKey)
                return null; // Another map or DLC: kept for when it matches.
            // Written for the project where it is now (a moved project: its files are elsewhere, nothing is offered).
            var roots = new[] { _state.Project?.Folder }.Concat(_state.ExtraProjects.Select(p => p.Folder)).OfType<string>()
                .Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)) + Path.DirectorySeparatorChar).ToList();
            if (batch.Targets.Any(t => !roots.Any(r => t.StartsWith(r, StringComparison.OrdinalIgnoreCase))))
                return null;
            var date = DateTime.FromBinary(long.Parse(header[..bar], System.Globalization.CultureInfo.InvariantCulture));
            return batch.Count > 0
                ? new Recovery(file, date, [], batch.Targets.Select(Path.GetFileName).OfType<string>().ToList(), batch)
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException or ArgumentException)
        {
            try
            {
                Directory.Move(Directory.Exists(folder) ? folder : folder + ".old", folder + ".damaged-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int IndexOf(IReadOnlyList<IEdit> list, IEdit edit)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], edit))
                return i;
        return -1;
    }

    private Recovery? Read(string file)
    {
        try
        {
            if (!File.Exists(file))
                return null;
            using var stream = File.OpenRead(file);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadString() != Magic || reader.ReadInt32() != Format || reader.ReadString() != _loadKey)
                return null; // Another map, DLC or version of NodeRunner: kept for when it matches.
            var date = DateTime.FromBinary(reader.ReadInt64());
            int count = reader.ReadInt32();
            // Each change takes at least 5 bytes (description and message lengths).
            if (count < 0 || count > (stream.Length - stream.Position) / 5)
                throw new InvalidDataException();
            var messages = new List<byte[]>(count);
            var descriptions = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                descriptions.Add(reader.ReadString());
                int length = reader.ReadInt32();
                if (length < 0 || length > stream.Length - stream.Position)
                    throw new InvalidDataException();
                messages.Add(reader.ReadBytes(length));
            }
            return count > 0 ? new Recovery(file, date, messages, descriptions) : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or InvalidDataException or ArgumentException)
        {
            KeepDamaged(file);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A damaged copy is set aside rather than overwritten by the next one.
    private static void KeepDamaged(string file)
    {
        try
        {
            File.Move(file, file + ".damaged", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
