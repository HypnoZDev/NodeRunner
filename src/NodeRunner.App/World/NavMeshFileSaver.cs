using NodeRunner.Data.FileSystem;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.NavMeshes;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.App.World;

// Writes the navmesh tiles changed by hand into a stream folder: each tile is rebuilt from its first version (the
// project's own file or the game's) with the changes, read back and checked before it replaces the previous one.
internal static class NavMeshFileSaver
{
    public static void Save(WorldLoader world, NavMeshEdits edits, NavMeshSource source, string folder, MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        int errors = report.Errors.Count;
        var names = Plan(world, edits, source, folder, report, batch, keepOriginals: false);
        if (report.Errors.Count > errors)
            return;
        try
        {
            batch.Commit();
            report.Saved.AddRange(names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($".ynv : {ex.Message}");
        }
    }

    // Builds and checks every tile, and adds its writing to batch. keepOriginals: the project's own file is about to be
    // replaced in its own stream folder, its first version is kept in "originaux". Returns the file names.
    public static List<string> Plan(WorldLoader world, NavMeshEdits edits, NavMeshSource source, string folder,
        MapFileSaver.Report report, FileBatch batch, bool keepOriginals)
    {
        var names = new List<string>();
        if (edits.IsEmpty)
            return names;
        if (world.NavMeshes is not { } catalog)
        {
            report.Errors.Add(L("navmesh non chargé : fichiers .ynv non écrits"));
            return names;
        }
        foreach (string name in edits.Tiles.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (NavMeshCatalog.KeyOf(name) is not { } key)
                {
                    report.Errors.Add(L($"{name} : nom de tuile de navmesh inconnu"));
                    continue;
                }
                string? own = source.ProjectFileOf(name);
                var first = own is not null ? NavMeshSource.ReadDisk(own) : catalog.ReadFile(key);
                if (first is null && !edits.HasOwnChanges(name))
                    continue; // Next to a changed tile, but no navmesh there.
                if (first is null)
                {
                    report.Errors.Add(L($"{name} : fichier du jeu introuvable"));
                    continue;
                }
                var applied = edits.Apply(name, first);
                var bytes = YnvWriter.Write(applied);
                // Read back: a file the game could not read must never replace a good one.
                var back = YnvReader.ReadFile(ResourceFile.Read(bytes).Content);
                if (back.Polygons.Count != applied.Polygons.Count || back.Vertices.Count != applied.Vertices.Count)
                    throw new InvalidDataException(L("relecture différente"));
                string target = Path.Combine(folder, name);
                if (keepOriginals && own is not null && string.Equals(Path.GetFullPath(own), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                    batch.CopyIfMissing(own, NavMeshSource.OriginalOf(folder, name));
                batch.Write(target, bytes);
                names.Add(name);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{name} : {ex.Message}");
            }
        }
        return names;
    }

    // The tiles written before whose changes were all undone: the project's own file gets its first version back, a
    // game's tile is no longer needed in the stream folder.
    public static void PlanRemovals(IEnumerable<string> savedBefore, NavMeshEdits edits, string stream, FileBatch batch)
    {
        foreach (string name in savedBefore.Where(n => !edits.Changes(n)))
        {
            string own = Path.Combine(stream, name);
            string original = NavMeshSource.OriginalOf(stream, name);
            if (File.Exists(original))
                batch.MoveOver(original, own);
            else
                batch.Delete(own);
        }
    }
}
