using NodeRunner.Data.Audio;
using NodeRunner.Data.Collisions;
using NodeRunner.Data.Maps;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Exports the modified map files as a FiveM resource, ready to be copied into a server's "resources" folder:
// &lt;folder&gt;\&lt;name&gt;\fxmanifest.lua and &lt;folder&gt;\&lt;name&gt;\stream\*.ymap.
internal static class ResourceExporter
{
    public enum TargetState { New, Ours, Foreign }

    // Whether the resource folder can be written: new, a previous NodeRunner export, or someone else's folder.
    public static TargetState Inspect(string resourceFolder)
    {
        if (!Directory.Exists(resourceFolder) || !Directory.EnumerateFileSystemEntries(resourceFolder).Any())
            return TargetState.New;
        // An export that failed mid-way may have left only its work folder: still ours, the next export puts it back.
        if (Directory.Exists(Path.Combine(resourceFolder, WorkFolderName)))
            return TargetState.Ours;
        string manifest = Path.Combine(resourceFolder, FiveMResource.ManifestFileName);
        try
        {
            return File.Exists(manifest) && FiveMResource.IsGeneratedManifest(File.ReadAllText(manifest))
                ? TargetState.Ours
                : TargetState.Foreign;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TargetState.Foreign;
        }
    }

    // Files of the project's stream folder (models, textures, collisions of an imported mapping or mod, files saved in an
    // earlier session): those the export does not write again are copied as they are.
    public static List<string> ProjectFiles(string? projectStream)
    {
        if (projectStream is null || !Directory.Exists(projectStream))
            return [];
        try
        {
            return MappingImport.FindFiles(projectStream).Files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static MapFileSaver.Report Export(WorldLoader world, IReadOnlyList<MapData> maps, IReadOnlyList<int> pathAreas, string resourceFolder,
        IReadOnlyList<CollisionFileCut> collisionCuts, IReadOnlyList<OccluderFileCut> occlusionCuts, CollisionEdits collisionEdits,
        string occluderFileName, IReadOnlyList<string> interiorFiles, string? projectStream, out List<string> copied, out List<string> fromLibrary,
        NavMeshEdits? navMeshEdits = null, NavMeshSource? navMeshSource = null, GrassEdits? grassEdits = null, string? grassFileName = null,
        string? waterXml = null, IReadOnlyList<Data.Trains.TrainTrack>? trainTracks = null, AudioEdits? audioEdits = null)
    {
        copied = [];
        fromLibrary = [];
        var state = Inspect(resourceFolder);
        if (state == TargetState.Foreign)
            return new MapFileSaver.Report([], [L("ce dossier existe déjà et n'a pas été créé par NodeRunner")]);

        // Everything is written in a work folder first (same disk, so the files are then moved, not copied): the previous
        // export stays untouched until the new one is complete. The staged folder keeps the resource's name, used in file names.
        bool created = !Directory.Exists(resourceFolder);
        string work = Path.Combine(resourceFolder, WorkFolderName);
        string run = Path.Combine(work, Guid.NewGuid().ToString("N"));
        string staging = Path.Combine(run, "new", Path.GetFileName(Path.TrimEndingDirectorySeparator(resourceFolder)));
        bool keepWork = false;
        FileStream? exportLock = null;
        try
        {
            try
            {
                Directory.CreateDirectory(work);
                exportLock = Lock(work);
                if (exportLock is null)
                    return new MapFileSaver.Report([], [L("un autre export de cette ressource est en cours")]);
                if (RecoverPending(resourceFolder, work) is { } pending)
                    return new MapFileSaver.Report([], [pending]);
                Directory.CreateDirectory(staging);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new MapFileSaver.Report([], [L($"impossible de préparer l'export dans {work} : {ex.Message}")]);
            }
            MapFileSaver.Report report;
            try
            {
                report = Write(world, maps, pathAreas, staging, collisionCuts, occlusionCuts, collisionEdits, occluderFileName,
                    interiorFiles, projectStream, copied, out fromLibrary, navMeshEdits, navMeshSource, grassEdits, grassFileName, waterXml,
                    trainTracks is { Count: > 0 } ? TrainTrackResource.Files(Path.GetFileName(Path.TrimEndingDirectorySeparator(resourceFolder)), trainTracks) : null,
                    audioEdits);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An unexpected error in a writer: the export stops, the previous one stays as it was.
                Diagnostics.ErrorLog.Add(L("Export"), ex);
                report = new MapFileSaver.Report([], [L($"erreur inattendue ({ex.GetType().Name}) : {ex.Message}")]);
            }
            if (report.Errors.Count > 0)
            {
                if (state == TargetState.Ours)
                    report.Errors.Add(L("l'export précédent n'a pas été modifié"));
                return report;
            }
            string? error = Commit(staging, resourceFolder, run, out keepWork, out var kept);
            if (error is not null)
                report.Errors.Add(error);
            report.Kept.AddRange(kept);
            return report;
        }
        finally
        {
            try
            {
                if (!keepWork && Directory.Exists(run))
                    Directory.Delete(run, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            exportLock?.Dispose();
            try
            {
                if (Directory.Exists(work) && !Directory.EnumerateFileSystemEntries(work).Any())
                    Directory.Delete(work);
                if (created && Directory.Exists(resourceFolder) && !Directory.EnumerateFileSystemEntries(resourceFolder).Any())
                    Directory.Delete(resourceFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal const string WorkFolderName = ".noderunner-export";

    // Files written by the last export, so that the next one removes only those (relative paths, one per line).
    internal const string InventoryFileName = ".noderunner-files";

    // Written before a commit touches the resource, removed once it is complete: while it exists, the files it lists can
    // be put back from the run's "old" folder. Lines: "-" + an original set aside, "+" + a new file placed.
    private const string JournalFileName = "journal";
    private const string LockFileName = "lock";

    // Held for the whole export, so that two exports (two windows, Ctrl+S sending to the game...) never mix their files.
    internal static FileStream? Lock(string work)
    {
        try
        {
            return new FileStream(Path.Combine(work, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // Finishes putting back the originals of an earlier export that failed or was stopped mid-way. Returns the error
    // when some could not be: the new export must not start, the originals stay where they are.
    internal static string? RecoverPending(string resourceFolder, string work)
    {
        foreach (var run in Directory.EnumerateDirectories(work))
        {
            if (Path.GetFileName(run).Equals(BackupFolderName, StringComparison.OrdinalIgnoreCase))
            {
                // Left by an older version when it could not put the originals back: they sit directly in it.
                var left = RestoreOlderBackup(resourceFolder, run, out string? why);
                if (left.Count > 0)
                    return L($"un export précédent n'a pas pu être remis en place ({why}) : fichiers d'origine à remettre à la main depuis {run} : {string.Join(", ", left)}");
                continue;
            }
            if (!File.Exists(Path.Combine(run, JournalFileName)))
            {
                // A finished or never started run: nothing in it is needed any more.
                try
                {
                    Directory.Delete(run, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                continue;
            }
            var failed = Restore(resourceFolder, run, out string? reason);
            if (failed.Count > 0)
                return L($"un export précédent n'a pas pu être remis en place ({reason}) : fichiers d'origine à remettre à la main depuis {Path.Combine(run, BackupFolderName)} : {string.Join(", ", failed)}");
            try
            {
                Directory.Delete(run, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    private const string BackupFolderName = "old";

    // Puts the staged files in place of the previous export's (a file no longer exported does not stay in it). Only the
    // files listed by the previous export's inventory are removed: those the user added are kept. An export made before
    // the inventory existed has none: its streamed files no longer written are kept and listed in kept. The new inventory
    // is placed with the other files. On failure, the previous files are put back. Returns the error, if any; keepWork
    // when the previous files could not all be put back (they stay in run, and the next export finishes the job).
    internal static string? Commit(string staging, string resourceFolder, string run, out bool keepWork, out List<string> kept)
    {
        keepWork = false;
        kept = [];
        var added = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(staging, f))
            .Where(f => !f.Equals(InventoryFileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        try
        {
            File.WriteAllLines(Path.Combine(staging, InventoryFileName), added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return L($"impossible de remplacer l'export précédent, il est conservé : {ex.Message}");
        }
        added.Add(InventoryFileName);
        var addedSet = added.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        if (ReadInventory(resourceFolder) is { } previous)
            removed.AddRange(previous.Where(r => File.Exists(Path.Combine(resourceFolder, r))));
        else
        {
            var old = new List<string>();
            string stream = Path.Combine(resourceFolder, FiveMResource.StreamFolderName);
            if (Directory.Exists(stream))
                old.AddRange(Directory.EnumerateFiles(stream).Where(IsStreamedFile).Select(f => Path.GetRelativePath(resourceFolder, f)));
            string audio = Path.Combine(resourceFolder, FiveMResource.AudioFolderName);
            if (Directory.Exists(audio))
                old.AddRange(Directory.EnumerateFiles(audio, "*_game.dat151.rel").Select(f => Path.GetRelativePath(resourceFolder, f)));
            kept.AddRange(old.Where(r => !addedSet.Contains(r)).Select(Path.GetFileName).OfType<string>());
        }
        removed.AddRange(added.Where(r => File.Exists(Path.Combine(resourceFolder, r))));
        removed = removed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // The journal is complete on disk before the first move (written aside, then renamed).
        string journal = Path.Combine(run, JournalFileName);
        try
        {
            Directory.CreateDirectory(run);
            string partial = journal + ".tmp";
            File.WriteAllLines(partial, removed.Select(f => "-" + f).Concat(added.Select(f => "+" + f)));
            File.Move(partial, journal, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return L($"impossible de remplacer l'export précédent, il est conservé : {ex.Message}");
        }

        string backup = Path.Combine(run, BackupFolderName);
        try
        {
            foreach (var file in removed)
                MoveFile(Path.Combine(resourceFolder, file), Path.Combine(backup, file));
            foreach (var file in added)
                MoveFile(Path.Combine(staging, file), Path.Combine(resourceFolder, file));
            File.Delete(journal); // The new export is now the one in place.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var failed = Restore(resourceFolder, run, out string? reason);
            if (failed.Count > 0)
            {
                keepWork = true;
                return L($"impossible de remplacer l'export précédent ({ex.Message}) ni de le remettre en place ({reason}) : fichiers d'origine dans {backup}, remis en place au prochain export : {string.Join(", ", failed)}");
            }
            return L($"impossible de remplacer l'export précédent, il est conservé : {ex.Message}");
        }
    }

    // Puts back the originals a commit set aside and removes the new files it placed where nothing was. Every file is
    // tried, so that a single locked one does not stop the others; those still to do are returned (none: the journal is
    // removed). Can be run again on what is left.
    internal static List<string> Restore(string resourceFolder, string run, out string? reason)
    {
        reason = null;
        var failed = new List<string>();
        string journal = Path.Combine(run, JournalFileName);
        List<string> removed = [], added = [];
        try
        {
            string root = Path.GetFullPath(resourceFolder) + Path.DirectorySeparatorChar;
            foreach (var line in File.ReadAllLines(journal))
            {
                if (line.Length < 2 || !Inside(root, line[1..]))
                    continue;
                (line[0] == '-' ? removed : added).Add(line[1..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ex.Message;
            return [JournalFileName];
        }
        string backup = Path.Combine(run, BackupFolderName);
        var hadOriginal = removed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in added.Where(f => !hadOriginal.Contains(f)))
        {
            try
            {
                string path = Path.Combine(resourceFolder, file);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason ??= ex.Message;
                failed.Add(file);
            }
        }
        foreach (var file in removed)
        {
            string saved = Path.Combine(backup, file);
            if (!File.Exists(saved))
                continue; // Never set aside, or already put back.
            try
            {
                string path = Path.Combine(resourceFolder, file);
                if (File.Exists(path))
                    File.Delete(path);
                MoveFile(saved, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason ??= ex.Message;
                failed.Add(file);
            }
        }
        if (failed.Count == 0)
        {
            try
            {
                File.Delete(journal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = ex.Message;
                failed.Add(JournalFileName);
            }
        }
        return failed;
    }

    private static List<string> RestoreOlderBackup(string resourceFolder, string backup, out string? reason)
    {
        reason = null;
        var failed = new List<string>();
        foreach (var saved in Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories))
        {
            string file = Path.GetRelativePath(backup, saved);
            try
            {
                string path = Path.Combine(resourceFolder, file);
                if (File.Exists(path))
                    File.Delete(path);
                MoveFile(saved, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason ??= ex.Message;
                failed.Add(file);
            }
        }
        if (failed.Count == 0)
        {
            try
            {
                Directory.Delete(backup, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return failed;
    }

    private static bool Inside(string root, string relative)
    {
        try
        {
            return Path.GetFullPath(Path.Combine(root, relative)).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // The previous export's files, null when it has no inventory (none yet, or made before it existed).
    private static List<string>? ReadInventory(string resourceFolder)
    {
        string path = Path.Combine(resourceFolder, InventoryFileName);
        try
        {
            if (!File.Exists(path))
                return null;
            string root = Path.GetFullPath(resourceFolder) + Path.DirectorySeparatorChar;
            return File.ReadAllLines(path).Where(l => l.Length > 0)
                .Where(l => Inside(root, l)
                    && !l.Equals(InventoryFileName, StringComparison.OrdinalIgnoreCase)
                    && !l.StartsWith(WorkFolderName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void MoveFile(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
    }

    private static MapFileSaver.Report Write(WorldLoader world, IReadOnlyList<MapData> maps, IReadOnlyList<int> pathAreas, string resourceFolder,
        IReadOnlyList<CollisionFileCut> collisionCuts, IReadOnlyList<OccluderFileCut> occlusionCuts, CollisionEdits collisionEdits,
        string occluderFileName, IReadOnlyList<string> interiorFiles, string? projectStream, List<string> copied, out List<string> fromLibrary,
        NavMeshEdits? navMeshEdits, NavMeshSource? navMeshSource, GrassEdits? grassEdits, string? grassFileName, string? waterXml,
        List<(string Path, string Text)>? trainFiles, AudioEdits? audioEdits)
    {
        fromLibrary = [];
        string stream = Path.Combine(resourceFolder, FiveMResource.StreamFolderName);
        var report = new MapFileSaver.Report([], []);
        LodFileSaver.Plan? lods = null;
        if (maps.Count > 0)
        {
            Directory.CreateDirectory(stream);
            lods = LodFileSaver.Prepare(world, maps, Path.GetFileName(Path.TrimEndingDirectorySeparator(resourceFolder)), stream, report);
            var saved = MapFileSaver.Save(world, maps, stream, markSaved: false, lods?.Links);
            report.Saved.AddRange(saved.Saved);
            report.Errors.AddRange(saved.Errors);
            if (lods is not null)
                LodFileSaver.Save(world, lods, stream, report);
        }
        PathFileSaver.Save(world, pathAreas, stream, report, markSaved: false);
        if (world.Scenarios is { } scenarios)
            ScenarioFileSaver.Save(world, scenarios.RegionsToSave.ToList(), stream, report, markSaved: false);
        InteriorFileSaver.Save(world, interiorFiles, stream, report);
        var own = ProjectFiles(projectStream);
        bool navMesh = navMeshEdits is { IsEmpty: false };
        bool grass = grassEdits is { IsEmpty: false };
        bool water = waterXml is not null;
        bool trains = trainFiles is { Count: > 0 };
        if (report.Saved.Count == 0 && collisionEdits.Files.Count == 0 && OccluderMaps.Capture(world, occluderFileName).IsEmpty && own.Count == 0 && !navMesh
            && !grass && !water && !trains)
            return report;
        if (water)
        {
            try
            {
                Directory.CreateDirectory(resourceFolder);
                File.WriteAllText(Path.Combine(resourceFolder, FiveMResource.WaterFileName), waterXml);
                File.WriteAllText(Path.Combine(resourceFolder, FiveMResource.WaterScriptName), FiveMResource.WaterScript());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{FiveMResource.WaterFileName} : {ex.Message}");
            }
        }
        if (trainFiles is { Count: > 0 })
        {
            try
            {
                foreach (var (path, text) in trainFiles)
                {
                    string file = Path.Combine(resourceFolder, path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, text);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{TrainTrackResource.ListFileName} : {ex.Message}");
            }
        }
        if (grass)
        {
            Directory.CreateDirectory(stream);
            GrassFileSaver.Save(world, grassEdits!, grassFileName ?? $"{FiveMResource.DefaultName}_grass.ymap", stream, report);
        }
        CollisionFileSaver.Save(world, collisionEdits, collisionCuts, stream, report);
        if (navMesh)
            NavMeshFileSaver.Save(world, navMeshEdits!, navMeshSource ?? NavMeshSource.Game, stream, report);
        OccluderFileSaver.Save(world, occlusionCuts, occluderFileName, stream, report);
        CopyProjectFiles(own, stream, report, copied);
        fromLibrary = LibraryFileSaver.Copy(world, stream, report.Saved.Concat(copied).ToList(), report);
        var files = report.Saved.Concat(copied).Concat(fromLibrary).ToList();
        AudioOcclusionFileSaver.Save(world, files, interiorFiles, stream, report);
        files = report.Saved.Concat(copied).Concat(fromLibrary).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var newTypes = NewTypeFiles(world, files);
        ManifestFileSaver.Save(world, files, newTypes, stream, report);
        string? audioGameData = AudioGameDataFileSaver.Save(world, files, interiorFiles, resourceFolder, report, audioEdits);
        files = report.Saved.Concat(copied).Concat(fromLibrary).ToList();
        var extraLines = CopyResourceExtras(projectStream, resourceFolder, report, copied);
        try
        {
            File.WriteAllText(Path.Combine(resourceFolder, FiveMResource.ManifestFileName),
                FiveMResource.BuildManifest(Program.Author, Program.Version, files, newTypes, audioGameData, extraLines, water,
                    trainFiles?.Select(f => f.Path).ToList()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{FiveMResource.ManifestFileName} : {ex.Message}");
        }
        if (audioGameData is not null)
            report.Saved.Add(audioGameData);
        return report;
    }

    // The data files kept from an imported resource (ResourceExtras) and their manifest lines.
    private static List<string> CopyResourceExtras(string? projectStream, string resourceFolder, MapFileSaver.Report report, List<string> copied)
    {
        if (projectStream is null || Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(projectStream)) is not { } project
            || !MapProject.Exists(project))
            return [];
        var lines = ResourceExtras.ReadLines(project);
        if (lines.Count == 0)
            return [];
        foreach (string file in ResourceExtras.ReadFiles(project))
        {
            string target = Path.Combine(resourceFolder, file);
            if (File.Exists(target))
                continue; // Written by the export itself (its own audio settings...).
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(project, ResourceExtras.FolderName, file), target);
                copied.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{file} : {ex.Message}");
            }
        }
        return lines;
    }

    // A file written by the export (modified map, collision...) wins over the project's copy of the same name.
    private static void CopyProjectFiles(List<string> own, string stream, MapFileSaver.Report report, List<string> copied)
    {
        var written = report.Saved.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in own)
        {
            string name = Path.GetFileName(file);
            if (written.Contains(name))
                continue;
            try
            {
                Directory.CreateDirectory(stream);
                File.Copy(file, Path.Combine(stream, name), overwrite: true);
                copied.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{name} : {ex.Message}");
            }
        }
    }

    // The .ytyp files written that the game does not have (interiors made by the user).
    public static List<string> NewTypeFiles(WorldLoader world, IEnumerable<string> saved)
    {
        var types = saved.Where(f => f.EndsWith(".ytyp", StringComparison.OrdinalIgnoreCase)).ToList();
        if (types.Count == 0 || world.Content is not { } content)
            return [];
        var game = content.EnumerateFiles(".ytyp", withInactiveFallback: true)
            .Where(p => !Data.FileSystem.GameContent.IsLooseFile(p))
            .Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return types.Where(t => !game.Contains(t)).ToList();
    }

    private static bool IsStreamedFile(string path) => MappingImport.IsStreamed(path);
}
