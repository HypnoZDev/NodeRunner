using System.Diagnostics;
using System.Text;
using NodeRunner.Data.Installation;
using NodeRunner.Data.Native.Archives;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Installs single-player packs in the game's "mods" folder, as mod managers do: the game's update.rpf is copied there
// once (tables in clear), the pack is added to its dlclist.xml and its dlc.rpf goes to mods\update\x64\dlcpacks\<name>\.
// The game's own files are never written.
internal static class SoloPackInstaller
{
    public enum Support { Ready, NoModsLoader, NoAsiLoader, Enhanced, NoGame }

    // The mods folder is read by OpenIV.asi, itself loaded by an ASI loader (a DLL the game loads by its name).
    public const string ModsLoader = "OpenIV.asi";

    public const string OpenIvUrl = "https://openiv.com";

    // Names an ASI loader takes in the game folder (OpenIV's ASI Manager installs dinput8.dll); the game ships none.
    private static readonly string[] AsiLoaderNames = ["dinput8.dll", "version.dll", "winmm.dll", "dsound.dll", "xinput1_3.dll"];

    private const long SpareSpace = 256L * 1024 * 1024;

    public static Support Check(GameInstallation? game)
    {
        if (game is null)
            return Support.NoGame;
        if (game.Edition == GameEdition.Enhanced)
            return Support.Enhanced;
        if (!HasModsLoader(game))
            return Support.NoModsLoader;
        return AsiLoader(game) is null ? Support.NoAsiLoader : Support.Ready;
    }

    public static bool HasModsLoader(GameInstallation game) => File.Exists(Path.Combine(game.FolderPath, ModsLoader));

    // File name of the ASI loader found, or null.
    public static string? AsiLoader(GameInstallation game) =>
        AsiLoaderNames.FirstOrDefault(name => File.Exists(Path.Combine(game.FolderPath, name)));

    public static string ModsUpdate(GameInstallation game) => Path.Combine(game.FolderPath, "mods", "update", "update.rpf");

    public static string PackFolder(GameInstallation game, string name) =>
        Path.Combine(game.FolderPath, "mods", "update", "x64", "dlcpacks", name);

    public static bool IsGameRunning()
    {
        var processes = Process.GetProcessesByName("GTA5");
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    // Packs made by NodeRunner that the mods folder's dlclist.xml loads.
    public static List<string> Installed(GameInstallation game)
    {
        var result = new List<string>();
        string modsUpdate = ModsUpdate(game);
        if (!File.Exists(modsUpdate) || RpfEditor.IsEncrypted(modsUpdate))
            return result;
        byte[]? list;
        using (var editor = new RpfEditor(modsUpdate, writable: false))
            list = editor.Read(DlcList.PathInUpdate);
        if (list is null)
            return result;
        foreach (var entry in DlcList.Entries(list))
        {
            string name = entry.Trim().TrimEnd('/').Split('/', ':').Last();
            if (name.Length == 0 || !entry.StartsWith("dlcpacks:", StringComparison.OrdinalIgnoreCase))
                continue;
            string pack = Path.Combine(PackFolder(game, name), SoloPack.ArchiveName);
            if (!File.Exists(pack))
                continue;
            try
            {
                using var archive = new RpfEditor(pack, writable: false);
                if (archive.Read(SoloPack.SetupFileName) is { } setup && SoloPack.IsOurSetup(Encoding.UTF8.GetString(setup)))
                    result.Add(name);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Someone else's pack (encrypted or damaged): not listed.
            }
        }
        return result;
    }

    // The game's packs missing from the mods folder's list: its copy of update.rpf dates from before a game update.
    public static bool IsModsCopyOutdated(GameInstallation game, byte[]? gameList)
    {
        string modsUpdate = ModsUpdate(game);
        if (gameList is null || !File.Exists(modsUpdate) || RpfEditor.IsEncrypted(modsUpdate))
            return false;
        using var editor = new RpfEditor(modsUpdate, writable: false);
        if (editor.Read(DlcList.PathInUpdate) is not { } modsList)
            return false;
        var mods = DlcList.Entries(modsList).Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return DlcList.Entries(gameList).Any(e => !mods.Contains(Normalize(e)));
    }

    private static string Normalize(string entry) => entry.Trim().TrimEnd('/');

    // Kept beside the new dlc.rpf until the list is written: put back if the install stops.
    private const string PreviousSuffix = ".previous";

    // A pack folder being removed is first renamed "<name>.nrremoved-<id>", then deleted once the list no longer names it.
    private const string RemovedMarker = ".nrremoved-";

    // Test hook: called at each step of an install or an uninstall; a test throws from it to stop the work there.
    internal static Action<string>? StepReached;

    // The list is read and its new content computed before anything is written, the previous pack is kept until the
    // list names the new one, and any failure puts back what was there. Work cut short by a crash is finished or undone
    // by the next install or uninstall (Recover).
    public static void Install(GameInstallation game, string dlcRpf, string name, IProgress<string> progress, CancellationToken cancel = default)
    {
        if (IsGameRunning())
            throw new InvalidOperationException(L("Ferme GTA V avant d'installer le pack."));
        CheckName(name);
        string modsUpdate = ModsUpdate(game);
        if (!File.Exists(modsUpdate) || RpfEditor.IsEncrypted(modsUpdate))
            PrepareModsUpdate(game, modsUpdate, progress, cancel);

        using var editor = new RpfEditor(modsUpdate);
        var list = ReadList(editor);
        Recover(game, list);
        var updated = DlcList.Add(list, name);

        progress.Report(L("Copie du pack..."));
        string folder = PackFolder(game, name);
        string target = Path.Combine(folder, SoloPack.ArchiveName);
        string temp = target + ".tmp";
        string previous = target + PreviousSuffix;
        bool newFolder = !Directory.Exists(folder);
        bool kept = false, placed = false;
        try
        {
            Directory.CreateDirectory(folder);
            CopyToDisk(dlcRpf, temp, cancel);
            Step("copied");
            if (File.Exists(target))
            {
                File.Move(target, previous, overwrite: true);
                kept = true;
            }
            File.Move(temp, target);
            placed = true;
            Step("placed");
            if (updated is not null)
            {
                progress.Report(L("Ajout du pack à dlclist.xml..."));
                editor.Replace(DlcList.PathInUpdate, updated);
            }
            Step("listed");
        }
        catch
        {
            if (!Listed(modsUpdate, name, updated))
            {
                Undo(folder, target, temp, previous, newFolder, kept, placed);
                throw;
            }
        }
        TryDelete(previous);
    }

    // The list names the pack despite the failure (written before an error): the install went through.
    private static bool Listed(string modsUpdate, string name, byte[]? updated)
    {
        if (updated is null)
            return false;
        try
        {
            using var editor = new RpfEditor(modsUpdate, writable: false);
            return editor.Read(DlcList.PathInUpdate) is { } list && DlcList.Contains(list, name);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Undo(string folder, string target, string temp, string previous, bool newFolder, bool kept, bool placed)
    {
        try
        {
            TryDelete(temp);
            if (placed)
                File.Delete(target);
            if (kept)
                File.Move(previous, target, overwrite: true);
            if (newFolder && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left as it is: the previous pack is still beside it and Recover puts it back.
        }
    }

    // The folder is moved aside before the list changes (a file in use stops it there, nothing changed) and put back if
    // the list cannot be written. Deleting it comes last: if that fails, the pack is already out of the game and the
    // folder goes at the next install or uninstall.
    public static void Uninstall(GameInstallation game, string name)
    {
        if (IsGameRunning())
            throw new InvalidOperationException(L("Ferme GTA V avant de désinstaller le pack."));
        CheckName(name);
        string modsUpdate = ModsUpdate(game);
        using var editor = File.Exists(modsUpdate) && !RpfEditor.IsEncrypted(modsUpdate) ? new RpfEditor(modsUpdate) : null;
        var list = editor is null ? null : ReadList(editor);
        Recover(game, list);
        var updated = list is null ? null : DlcList.Remove(list, name);

        string folder = PackFolder(game, name);
        string? removed = null;
        if (Directory.Exists(folder))
        {
            removed = folder + RemovedMarker + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(folder, removed);
        }
        try
        {
            Step("moved");
            if (updated is not null)
                editor!.Replace(DlcList.PathInUpdate, updated);
            Step("unlisted");
        }
        catch
        {
            if (!Unlisted(modsUpdate, name, updated))
            {
                if (removed is not null)
                    MoveBack(removed, folder);
                throw;
            }
        }
        if (removed is not null)
            TryDeleteFolder(removed);
    }

    private static void MoveBack(string removed, string folder)
    {
        try
        {
            Directory.Move(removed, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Recover moves it back: the list still names the pack.
        }
    }

    // The list no longer names the pack despite the failure: the uninstall went through.
    private static bool Unlisted(string modsUpdate, string name, byte[]? updated)
    {
        if (updated is null)
            return false;
        try
        {
            using var editor = new RpfEditor(modsUpdate, writable: false);
            return editor.Read(DlcList.PathInUpdate) is { } list && !DlcList.Contains(list, name);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Finishes or undoes an install or an uninstall cut short: a new pack fully copied is kept (the list names it or
    // will), otherwise the previous one is put back; a pack folder moved aside goes back if the list still names the
    // pack, else it is deleted. list: the mods folder's dlclist.xml, null if there is none.
    private static void Recover(GameInstallation game, byte[]? list)
    {
        string packs = Path.GetDirectoryName(PackFolder(game, "x"))!;
        if (!Directory.Exists(packs))
            return;
        foreach (var removed in Directory.GetDirectories(packs, "*" + RemovedMarker + "*"))
        {
            string name = Path.GetFileName(removed);
            name = name[..name.IndexOf(RemovedMarker, StringComparison.Ordinal)];
            string folder = Path.Combine(packs, name);
            if (!Directory.Exists(folder) && list is not null && DlcList.Contains(list, name))
                Directory.Move(removed, folder);
            else
                TryDeleteFolder(removed);
        }
        foreach (var folder in Directory.GetDirectories(packs))
        {
            string target = Path.Combine(folder, SoloPack.ArchiveName);
            string previous = target + PreviousSuffix;
            TryDelete(target + ".tmp");
            if (!File.Exists(previous))
                continue;
            if (File.Exists(target))
                TryDelete(previous);
            else
                File.Move(previous, target);
        }
    }

    // Only a pack name: never a path that would reach another folder of the game.
    private static void CheckName(string name)
    {
        if (name.Length == 0 || !string.Equals(SoloPack.ToPackName(name), name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L($"Nom de pack invalide : {name}"));
    }

    private static byte[] ReadList(RpfEditor editor)
    {
        var list = editor.Read(DlcList.PathInUpdate)
            ?? throw new InvalidDataException(L("dlclist.xml introuvable dans mods\\update\\update.rpf."));
        DlcList.Validate(list);
        return list;
    }

    private static void CopyToDisk(string source, string target, CancellationToken cancel)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[4 << 20];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
        }
        output.Flush(flushToDisk: true);
    }

    private static void Step(string step) => StepReached?.Invoke(step);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried by the next Recover.
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried by the next Recover.
        }
    }

    // A copy of the game's update.rpf in the mods folder, with tables in clear so that its list can be changed. An
    // encrypted copy already there (made by another tool) is converted.
    private static void PrepareModsUpdate(GameInstallation game, string modsUpdate, IProgress<string> progress, CancellationToken cancel)
    {
        string source = File.Exists(modsUpdate) ? modsUpdate : Path.Combine(game.FolderPath, "update", "update.rpf");
        if (!File.Exists(source))
            throw new FileNotFoundException(L("update\\update.rpf introuvable dans le dossier du jeu."));
        long size = new FileInfo(source).Length;
        string? root = Path.GetPathRoot(Path.GetFullPath(modsUpdate));
        if (root is not null && new DriveInfo(root).AvailableFreeSpace < size + SpareSpace)
            throw new IOException(L($"Pas assez de place sur le disque {root} : il faut {(size + SpareSpace) / (1024 * 1024 * 1024.0):0.0} Go libres pour copier update.rpf dans mods."));

        progress.Report(L("Lecture des clés du jeu..."));
        var keys = new GameArchiveKeys().Load(game, null);
        Directory.CreateDirectory(Path.GetDirectoryName(modsUpdate)!);
        string temp = modsUpdate + ".tmp";
        try
        {
            int last = -1;
            RpfEditor.CopyAsOpen(source, temp, keys, new Progress(p =>
            {
                int percent = (int)(p * 100);
                if (percent != last)
                {
                    last = percent;
                    progress.Report(L($"Copie de update.rpf dans mods ({percent} %, une seule fois)..."));
                }
            }), cancel);
            File.Move(temp, modsUpdate, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    // Reports on the calling thread (IProgress<T> of the framework posts to the UI thread, which is not wanted here).
    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
