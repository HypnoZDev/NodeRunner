using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.App.World;

// Writes the grass map files changed with the grass brush into a stream folder: each one is the game's file with the
// changes (GrassEdits.Apply), read back and checked; the project's own grass file is made from a game grass file.
internal static class GrassFileSaver
{
    public static void Save(WorldLoader world, GrassEdits edits, string projectFileName, string folder, MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        int errors = report.Errors.Count;
        var names = Plan(world, edits, projectFileName, folder, report, batch);
        if (report.Errors.Count > errors)
            return;
        try
        {
            batch.Commit();
            report.Saved.AddRange(names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{L("herbe")} : {ex.Message}");
        }
    }

    // Builds and checks every changed grass file and adds its writing to batch. Returns the file names.
    public static List<string> Plan(WorldLoader world, GrassEdits edits, string projectFileName, string folder, MapFileSaver.Report report, FileBatch batch)
    {
        var names = new List<string>();
        if (edits.IsEmpty)
            return names;
        if (world.Content is not { } content || world.Maps is not { } library)
        {
            report.Errors.Add(L("Aucune carte chargée."));
            return names;
        }
        foreach (string file in edits.Files.Order(StringComparer.OrdinalIgnoreCase))
        {
            bool own = file == GrassEdits.ProjectFile;
            string name = own ? projectFileName : Path.GetFileName(file);
            try
            {
                string? source = own ? Template(library) : file;
                if (source is null || content.ReadFile(source) is not { } bytes || content.GetResourceHeader(source) is not { } header)
                {
                    report.Errors.Add(L($"{name} : fichier d'herbe du jeu introuvable"));
                    continue;
                }
                var batches = edits.Apply(file, own ? [] : YmapGrass.Read(bytes, header));
                var (written, pageFlags) = YmapGrass.Write(bytes, header, batches,
                    own ? Joaat.Hash(Path.GetFileNameWithoutExtension(name)) : null);
                var resource = ResourceFile.Write(header with
                {
                    SystemFlags = (header.SystemFlags & 0xF0000000) | pageFlags,
                    GraphicsFlags = header.GraphicsFlags & 0xF0000000,
                }, written);
                Verify(resource, batches);
                batch.Write(Path.Combine(folder, name), resource);
                names.Add(name);
            }
            catch (InvalidDataException ex)
            {
                report.Errors.Add($"{name} : {ex.Message}");
            }
        }
        return names;
    }

    // Grass files written before that no longer have changes: not needed in the stream folder anymore.
    public static void PlanRemovals(IEnumerable<string> savedBefore, GrassEdits edits, string projectFileName, string folder, FileBatch batch)
    {
        foreach (string file in savedBefore.Where(f => !edits.Has(f)))
            batch.Delete(Path.Combine(folder, file == GrassEdits.ProjectFile ? projectFileName : Path.GetFileName(file)));
    }

    // A game grass file, model of the project's own (its descriptions and settings).
    private static string? Template(MapLibrary library) =>
        library.Maps.Where(m => m.HasGrass && !m.IsCustom && m.FilePath is not null).Select(m => m.FilePath).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();

    // Read back as the game would: the same batches, tuft for tuft.
    private static void Verify(byte[] file, IReadOnlyList<GrassBatch> batches)
    {
        var (header, content) = ResourceFile.Read(file);
        var back = YmapGrass.Read(content, header);
        if (back.Count != batches.Count)
            throw new InvalidDataException(L("vérification échouée (nombre de lots d'herbe)"));
        for (int i = 0; i < back.Count; i++)
        {
            if (back[i].ArchetypeHash != batches[i].ArchetypeHash || !back[i].Instances.AsSpan().SequenceEqual(batches[i].Instances))
                throw new InvalidDataException(L($"vérification échouée (lot d'herbe n° {i + 1})"));
        }
    }
}
