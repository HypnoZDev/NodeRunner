using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace NodeRunner.App;

// Replaces this copy of NodeRunner by the published ZIP of a newer version: downloaded, checked (address, SHA-256 given
// by GitHub, complete archive, version), every file extracted and read back in a work folder of the installation, a
// journal written, then each running file moved into the work folder (Windows allows it) and the new one moved to its
// place. Any failure, or a stop between two moves, puts the previous files back, at once or at the next start-up. The
// previous files are kept until the new version has opened its window. The user's settings.json, imgui.ini and data
// files are never replaced.
internal static class Updater
{
    public const string DownloadPrefix = "https://github.com/HypnoZDev/NodeRunner/releases/download/";
    internal const string WorkFolderName = ".noderunner-update";
    private const string JournalName = "journal.txt";
    private const string JournalHeader = "NodeRunner update 1";
    private const string NewFolder = "new";
    private const string OldFolder = "old";
    private const string FailedFolder = "failed";
    private const string LegacyOldSuffix = ".old";
    private const string LegacyCleanupFile = "update-cleanup.txt";
    private const long MaxDownload = 1L << 30;
    private const long MaxExtracted = 4L << 30;
    private const int MaxFiles = 5000;

    private static readonly string[] KeptFiles = ["settings.json", "imgui.ini"];
    private static readonly string DataFolder = "data" + Path.DirectorySeparatorChar;

    // Journal states: files being moved (a stop rolls back); all in place, new version not started yet; new version
    // started once without opening its window.
    internal enum Stage { Installing, Placed, Started }

    public static string AppFolder => AppContext.BaseDirectory;

    // Whether NodeRunner can write its own folder (not under Program Files...).
    public static bool CanWrite(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, $"update-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsTrustedUrl(string url) =>
        url.StartsWith(DownloadPrefix, StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !url.Contains("..", StringComparison.Ordinal);

    // Downloads the archive to a temporary file and checks its SHA-256 (hex). Returns its path; nothing is left on failure.
    public static async Task<string> DownloadAsync(string url, string sha256, IProgress<double> progress, CancellationToken cancel)
    {
        if (!IsTrustedUrl(url))
            throw new InvalidDataException(L("adresse de téléchargement inattendue"));
        string folder = Path.Combine(Path.GetTempPath(), "NodeRunner");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"update-{Guid.NewGuid():N}.zip");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NodeRunner-Studio");
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long? length = response.Content.Headers.ContentLength;
            if (length > MaxDownload)
                throw new InvalidDataException(L("archive trop grande"));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[1 << 16];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownload)
                        throw new InvalidDataException(L("archive trop grande"));
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                    if (length > 0)
                        progress.Report((double)total / length.Value);
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L("l'archive téléchargée ne correspond pas à celle publiée (empreinte SHA-256 différente)"));
            return path;
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static string Root(string appFolder)
    {
        string root = Path.GetFullPath(appFolder);
        return root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
    }

    private static string Work(string appFolder) => Path.Combine(Root(appFolder), WorkFolderName);

    // A relative path of the journal or the archive, or null when it could leave the installation or enter the work folder.
    private static string? Checked(string root, string relative)
    {
        string name = relative.Replace('\\', '/').TrimStart('/');
        if (name.Length == 0 || Path.IsPathRooted(name) || name.Contains(':') || name.Split('/').Any(p => p is "" or "." or ".."))
            return null;
        if (name.Equals(WorkFolderName, StringComparison.OrdinalIgnoreCase) || name.StartsWith(WorkFolderName + "/", StringComparison.OrdinalIgnoreCase))
            return null;
        string target = Path.GetFullPath(Path.Combine(root, name));
        return target.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? name.Replace('/', Path.DirectorySeparatorChar) : null;
    }

    // Prepares then applies at once (tests). stopAfterMoves: simulates a stop after that many moves, the journal left
    // as a crash would leave it.
    public static void Install(string zipPath, string appFolder, string version, int stopAfterMoves = -1)
    {
        using var update = Prepare(zipPath, appFolder, version);
        update.Apply(stopAfterMoves);
    }

    // Extracts and reads back the archive's files in the work folder, while NodeRunner keeps running: the installation
    // is untouched. version: the one announced, checked against the archive. Holds the lock of the folder until disposed.
    public static PreparedUpdate Prepare(string zipPath, string appFolder, string version)
    {
        string root = Root(appFolder);
        string work = Work(appFolder);
        Directory.CreateDirectory(work);
        var guard = Lock(work);
        try
        {
            if (File.Exists(Path.Combine(work, JournalName)))
                throw new IOException(L("une mise à jour précédente n'est pas terminée : relance NodeRunner pour la reprendre"));
            DeleteFolder(work, keep: "lock");
            string staged = Path.Combine(work, NewFolder);
            List<string> names;
            try
            {
                names = Extract(zipPath, root, staged, version);
            }
            catch
            {
                DeleteFolder(staged);
                throw;
            }
            // The program files last: a stop in the middle leaves the previous NodeRunner.exe in place as long as possible.
            names = [.. names.OrderBy(n => n.Equals("NodeRunner.exe", StringComparison.OrdinalIgnoreCase) ? 2 : n.Equals("NodeRunner.dll", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
            return new PreparedUpdate(appFolder, version, names, guard);
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    internal sealed class PreparedUpdate : IDisposable
    {
        private readonly string _appFolder;
        private readonly List<string> _names;
        private FileStream? _guard;
        private bool _applied;

        public PreparedUpdate(string appFolder, string version, List<string> names, FileStream guard)
        {
            _appFolder = appFolder;
            Version = version;
            _names = names;
            _guard = guard;
        }

        public string Version { get; }

        // Puts the prepared files in place of this copy's, once NodeRunner is closing: journal first, then each previous
        // file into old/ and the new one in its place. Any failure puts the previous files back.
        public void Apply(int stopAfterMoves = -1)
        {
            ObjectDisposedException.ThrowIf(_guard is null, this);
            if (_applied)
                throw new InvalidOperationException();
            _applied = true;
            string root = Root(_appFolder);
            string work = Work(_appFolder);
            string staged = Path.Combine(work, NewFolder);
            WriteJournal(work, Stage.Installing, Version, _names);
            int moves = 0;
            try
            {
                foreach (string name in _names)
                {
                    string target = Path.Combine(root, name);
                    if (File.Exists(target))
                    {
                        Move(target, Path.Combine(work, OldFolder, name));
                        if (++moves == stopAfterMoves)
                            return;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(Path.Combine(staged, name), target);
                    if (++moves == stopAfterMoves)
                        return;
                }
                WriteJournal(work, Stage.Placed, Version, _names);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var failed = RollBack(_appFolder);
                if (failed.Count > 0)
                    throw new IOException(L($"la mise à jour n'a pas pu remplacer les fichiers et n'a pas pu remettre tous les anciens ({ex.Message}). {Describe(failed)}"), ex);
                throw new IOException(L($"la mise à jour n'a pas pu remplacer les fichiers, la version actuelle est gardée : {ex.Message}"), ex);
            }
        }

        // Not applied: the prepared files go.
        public void Dispose()
        {
            if (_guard is null)
                return;
            if (!_applied)
                DeleteFolder(Path.Combine(Work(_appFolder), NewFolder));
            _guard.Dispose();
            _guard = null;
        }
    }

    private static List<string> Extract(string zipPath, string root, string staged, string version)
    {
        var names = new List<string>();
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entries = new List<(ZipArchiveEntry Entry, string Name)>();
            long budget = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0)
                    continue;
                string name = Checked(root, entry.FullName) ?? throw new InvalidDataException(L($"chemin refusé dans l'archive : {entry.FullName}"));
                if (KeptFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
                    || (name.StartsWith(DataFolder, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(root, name))))
                    continue;
                if (entries.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(L($"chemin refusé dans l'archive : {entry.FullName}"));
                budget += entry.Length;
                entries.Add((entry, name));
            }
            if (entries.Count > MaxFiles || budget > MaxExtracted
                || !entries.Any(e => e.Name.Equals("NodeRunner.exe", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(L("cette archive n'est pas une version de NodeRunner"));
            foreach (var (entry, name) in entries)
            {
                string file = Path.Combine(staged, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using (var input = entry.Open())
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
                    CopyAtMost(input, output, entry.Length);
                if (new FileInfo(file).Length != entry.Length)
                    throw new InvalidDataException(L("cette archive n'est pas une version de NodeRunner"));
                names.Add(name);
            }
        }
        string dll = Path.Combine(staged, "NodeRunner.dll");
        if (!File.Exists(dll))
            throw new InvalidDataException(L("cette archive n'est pas une version de NodeRunner"));
        CheckVersion(dll, version);
        return names;
    }

    private static void CopyAtMost(Stream input, Stream output, long length)
    {
        var buffer = new byte[1 << 16];
        long total = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            total += read;
            if (total > length)
                throw new InvalidDataException(L("cette archive n'est pas une version de NodeRunner"));
            output.Write(buffer, 0, read);
        }
    }

    // One update at a time for this installation (another NodeRunner open on the same folder).
    private static FileStream Lock(string work)
    {
        try
        {
            return new FileStream(Path.Combine(work, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException(L("une autre mise à jour de ce dossier est en cours"), ex);
        }
    }

    private static bool IsLocked(string work)
    {
        try
        {
            using var guard = Lock(work);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
    }

    private static void CheckVersion(string dll, string version)
    {
        string? found = FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Split('+')[0];
        if (!string.Equals(found, version, StringComparison.Ordinal))
            throw new InvalidDataException(L($"l'archive contient la version {found}, pas la {version}"));
    }

    private static void WriteJournal(string work, Stage stage, string version, IEnumerable<string> names)
    {
        string path = Path.Combine(work, JournalName);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
        using (var writer = new StreamWriter(stream))
        {
            writer.WriteLine(JournalHeader);
            writer.WriteLine(stage.ToString());
            writer.WriteLine(version);
            foreach (string name in names)
                writer.WriteLine(name);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private sealed record Journal(Stage Stage, string Version, List<string> Names);

    private static Journal? ReadJournal(string appFolder)
    {
        string path = Path.Combine(Work(appFolder), JournalName);
        if (!File.Exists(path))
            return null;
        string[] lines = File.ReadAllLines(path);
        if (lines.Length < 3 || lines[0] != JournalHeader || !Enum.TryParse<Stage>(lines[1], out var stage))
            throw new InvalidDataException(L("journal de mise à jour illisible"));
        string root = Root(appFolder);
        var names = new List<string>();
        foreach (string line in lines.Skip(3))
            names.Add(Checked(root, line) ?? throw new InvalidDataException(L("journal de mise à jour illisible")));
        return new Journal(stage, lines[2], names);
    }

    internal static Stage? PendingStage(string appFolder) => ReadJournal(appFolder)?.Stage;

    // Puts the previous files back, from the journal and what is on disk, so that it can be run again after a stop:
    // a file whose new version is no longer in new/ nor in failed/ is the new one, moved to failed/ (a running file can
    // be moved, not deleted), then old/ goes back. Returns the files that could not be put back, with their copy.
    internal static List<(string File, string Copy)> RollBack(string appFolder)
    {
        string root = Root(appFolder);
        string work = Work(appFolder);
        var journal = ReadJournal(appFolder);
        var failed = new List<(string, string)>();
        if (journal is null)
            return failed;
        foreach (string name in journal.Names.AsEnumerable().Reverse())
        {
            string target = Path.Combine(root, name);
            string old = Path.Combine(work, OldFolder, name);
            try
            {
                string failedCopy = Path.Combine(work, FailedFolder, name);
                if (File.Exists(target) && !File.Exists(Path.Combine(work, NewFolder, name)) && !File.Exists(failedCopy))
                    Move(target, failedCopy);
                if (File.Exists(old))
                {
                    if (File.Exists(target))
                        Move(target, failedCopy + "-" + Guid.NewGuid().ToString("N")[..8]);
                    File.Move(old, target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add((target, File.Exists(old) ? old : Path.Combine(work, NewFolder, name)));
            }
        }
        if (failed.Count == 0)
        {
            TryDelete(Path.Combine(work, JournalName));
            DeleteFolder(work);
        }
        return failed;
    }

    private static string Describe(List<(string File, string Copy)> failed) =>
        L("Fichiers à remettre à la main :") + "\n" + string.Join("\n", failed.Select(f => L($"{f.File} (copie : {f.Copy})")));

    internal enum StartAction { Continue, Restart }

    // At start-up, before anything else. ask: whether to go back to the previous version after a start of the new one
    // that never opened its window. Returns Restart when the files of the running version were replaced.
    public static StartAction Recover(string appFolder, Func<string, bool> ask, Action<string> tell)
    {
        try
        {
            LegacyCleanUp(appFolder);
            var journal = ReadJournal(appFolder);
            if (journal is null)
            {
                // Not while another copy prepares an update in it.
                if (Directory.Exists(Work(appFolder)) && !IsLocked(Work(appFolder)))
                    DeleteFolder(Work(appFolder));
                return StartAction.Continue;
            }
            switch (journal.Stage)
            {
                case Stage.Placed:
                    WriteJournal(Work(appFolder), Stage.Started, journal.Version, journal.Names);
                    return StartAction.Continue;
                case Stage.Started when !ask(L($"NodeRunner {journal.Version} a été installé mais ne s'est pas ouvert la dernière fois.\n\nRevenir à la version d'avant ?")):
                    Confirm(appFolder);
                    return StartAction.Continue;
            }
            var failed = RollBack(appFolder);
            if (failed.Count > 0)
            {
                tell(L($"La mise à jour interrompue n'a pas pu être annulée entièrement ; NodeRunner réessaiera au prochain démarrage.\n\n{Describe(failed)}"));
                return StartAction.Continue;
            }
            tell(journal.Stage == Stage.Installing
                ? L("La dernière mise à jour a été interrompue : la version d'avant a été remise en place.")
                : L("La version d'avant a été remise en place."));
            return StartAction.Restart;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            tell(L($"Mise à jour impossible : {ex.Message}"));
            return StartAction.Continue;
        }
    }

    // The new version has opened its window: the previous files go.
    public static void Confirm(string appFolder)
    {
        try
        {
            if (ReadJournal(appFolder) is not { Stage: Stage.Placed or Stage.Started })
                return;
            File.Delete(Path.Combine(Work(appFolder), JournalName));
            DeleteFolder(Work(appFolder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Left for the next start-up.
        }
    }

    // Starts the new copy; the caller then closes this one.
    // The new copy waits for this process to end before touching the installation.
    public static void Restart(string appFolder)
    {
        var start = new ProcessStartInfo(Path.Combine(appFolder, "NodeRunner.exe")) { UseShellExecute = false, WorkingDirectory = appFolder };
        start.ArgumentList.Add(AfterArgument);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Process.Start(start);
    }

    public const string AfterArgument = "--after";

    // At start-up: the copy that started this one has ended (at most 30 s).
    public static void WaitForPrevious(string[] args)
    {
        int at = Array.FindIndex(args, a => a.Equals(AfterArgument, StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], System.Globalization.CultureInfo.InvariantCulture, out int id))
            return;
        try
        {
            using var previous = Process.GetProcessById(id);
            previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already ended.
        }
    }

    // The .old files listed by the updater of versions up to 2.0.2, which installs the first version with this one.
    internal static void LegacyCleanUp(string appFolder)
    {
        string root = Root(appFolder);
        string list = Path.Combine(root, LegacyCleanupFile);
        if (!File.Exists(list))
            return;
        bool all = true;
        try
        {
            foreach (string file in File.ReadAllLines(list))
            {
                if (file.EndsWith(LegacyOldSuffix, StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(file)
                    && Path.GetFullPath(file).StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                    all &= TryDelete(file);
            }
            if (all)
                File.Delete(list);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    // Best effort: a file still in use (the previous version closing) goes at the next start-up.
    private static void DeleteFolder(string folder, string? keep = null)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            if (keep is null || !Path.GetFileName(file).Equals(keep, StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(file) != folder)
                TryDelete(file);
        foreach (string sub in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                Directory.Delete(sub);
            }
            catch (IOException)
            {
            }
        }
        if (keep is null)
        {
            try
            {
                Directory.Delete(folder);
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
