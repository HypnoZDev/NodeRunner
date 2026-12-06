using NodeRunner.Data.Collisions;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Native.Collisions;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Writes the collision files (.ybn) changed by hand, and those cut under deleted buildings at export, into a stream
// folder. Each file is rebuilt from the game's file (or the project's original one), read back and checked before it
// replaces the previous one.
internal static class CollisionFileSaver
{
    public static void Save(WorldLoader world, CollisionEdits edits, IReadOnlyList<CollisionFileCut> cuts, string folder,
        MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        int errors = report.Errors.Count;
        var names = Plan(world, edits, cuts, folder, report, batch);
        if (report.Errors.Count > errors)
            return;
        try
        {
            batch.Commit();
            report.Saved.AddRange(names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($".ybn : {ex.Message}");
        }
    }

    // Builds and checks every file, and adds its writing to batch (nothing is written yet). Returns the file names; a
    // file that cannot be built is reported and left out.
    public static List<string> Plan(WorldLoader world, CollisionEdits edits, IReadOnlyList<CollisionFileCut> cuts, string folder,
        MapFileSaver.Report report, FileBatch batch)
    {
        var names = new List<string>();
        var files = new Dictionary<string, (HashSet<int> Removed, Dictionary<int, byte> Materials, List<CollisionMove> Moves, List<Data.Models.Opening> Openings,
            Dictionary<int, ushort> Flags, List<PlacedTriangle> Added)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, edit) in edits.Files)
            files[path] = ([.. edit.Removed], new(edit.Materials), [.. edit.Moves], [.. edit.Openings.Select(o => o.Value)], new(edit.Flags), [.. edit.AddedNow()]);
        foreach (var cut in cuts)
        {
            if (!files.TryGetValue(cut.File.Path, out var file))
                files[cut.File.Path] = file = ([], [], [], [], [], []);
            file.Removed.UnionWith(cut.Polygons);
        }
        if (files.Count == 0)
            return names;
        if (world.Collisions is not { } catalog)
        {
            report.Errors.Add(L("collisions non chargées : fichiers .ybn non écrits"));
            return names;
        }

        foreach (var (path, (removed, materials, moves, openings, flags, added)) in files)
        {
            string name = Path.GetFileName(path);
            try
            {
                if (edits.IsCreated(path))
                {
                    PlanCreated(world, path, added, folder, batch, names);
                    continue;
                }
                if (catalog.Edit(path, removed, materials, moves, openings, flags, added) is not { } bytes)
                {
                    report.Errors.Add(L($"{name} : fichier du jeu introuvable"));
                    continue;
                }
                // Read back: a file the game could not read must never replace a good one.
                var (_, content) = ResourceFile.Read(bytes);
                _ = YbnReader.Read(content);
                string target = Path.Combine(folder, name);
                if (world.ProjectFiles?.StreamFileOf(path) is { } own && IsInside(own, folder))
                {
                    // The project's own file is replaced in place; its first version is kept to rebuild it next time.
                    target = own;
                    batch.CopyIfMissing(own, world.ProjectFiles.OriginalOf(own));
                }
                batch.Write(target, bytes);
                names.Add(name);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                report.Errors.Add($"{name} : {ex.Message}");
            }
        }
        return names;
    }

    // A file made by NodeRunner: written again from its shapes; none left, its last written copy goes.
    private static void PlanCreated(WorldLoader world, string path, List<PlacedTriangle> added, string folder, FileBatch batch, List<string> names)
    {
        string name = Path.GetFileName(path);
        string? own = world.ProjectFiles?.StreamFileOf(path) is { } file && IsInside(file, folder) ? file : null;
        string target = own ?? Path.Combine(folder, name);
        if (NewCollisionFile.Build(added) is not { } bytes)
        {
            if (File.Exists(target))
                batch.Delete(target);
            return;
        }
        var (_, content) = ResourceFile.Read(bytes);
        _ = YbnReader.Read(content);
        batch.Write(target, bytes);
        names.Add(name);
    }

    private static bool IsInside(string file, string folder) =>
        Path.GetFullPath(file).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
