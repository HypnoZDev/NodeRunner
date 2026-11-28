using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Writes the occluder map files changed by hand (moved, resized, deleted occluders, and the project's own file of
// created boxes), and those cut under deleted buildings at export, into a stream folder. Each file is rebuilt from
// the game's file, read back and checked before it replaces the previous one.
internal static class OccluderFileSaver
{
    // The names of the files written (added to report.Saved too).
    public static List<string> Save(WorldLoader world, IReadOnlyList<OccluderFileCut> cuts, string projectFileName, string folder,
        MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        int errors = report.Errors.Count;
        var written = Plan(world, cuts, projectFileName, folder, report, batch);
        if (report.Errors.Count > errors)
            return [];
        try
        {
            batch.Commit();
            report.Saved.AddRange(written);
            return written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add(L($"occlusion : {ex.Message}"));
            return [];
        }
    }

    // Builds and checks every file and adds its writing to batch (nothing is written yet): the names of the files.
    public static List<string> Plan(WorldLoader world, IReadOnlyList<OccluderFileCut> cuts, string projectFileName, string folder,
        MapFileSaver.Report report, FileBatch batch)
    {
        var written = new List<string>();
        var files = OccluderMaps.Get(world);
        var toWrite = files.Where(f => f.IsProject ? f.BoxCount > 0 : f.HasChanges || cuts.Any(c => Same(c, f))).ToList();
        if (toWrite.Count == 0)
            return written;
        if (world.Content is not { } content)
        {
            report.Errors.Add(L("carte non chargée : fichiers d'occlusion non écrits"));
            return written;
        }

        var writer = new OccluderFile();
        foreach (var file in toWrite)
        {
            var cut = cuts.FirstOrDefault(c => Same(c, file));
            var kept = file.Boxes.Where(b => !file.DeletedBoxes.Contains(b.Index) && cut?.Boxes.Contains(b.Index) != true).ToList();
            // The project's boxes: several files when they do not fit in one (name, name_2, name_3...).
            if (!file.IsProject)
            {
                Write(file, file.FileName, kept, cut);
                continue;
            }
            var parts = kept.Chunk(OccluderFile.MaxBoxesPerFile).ToList();
            var names = OccluderEdits.ProjectFileNames(projectFileName, kept.Count).ToList();
            for (int part = 0; part < parts.Count; part++)
                Write(file, names[part], [.. parts[part]], cut);
        }
        return written;

        void Write(OccluderMapFile file, string name, List<OccluderBox> boxes, OccluderFileCut? cut)
        {
            try
            {
                var triangles = new Dictionary<int, IReadOnlySet<int>>();
                foreach (int model in file.DeletedModels)
                    triangles[model] = Enumerable.Range(0, file.Occluders.Models[model].TriangleCount).ToHashSet();
                foreach (var (model, gone) in cut?.Triangles ?? new Dictionary<int, IReadOnlySet<int>>())
                {
                    if (!triangles.ContainsKey(model))
                        triangles[model] = gone;
                }
                int expectedTriangles = file.Occluders.Models.Sum(m => m.TriangleCount) - triangles.Values.Sum(t => t.Count);

                MapFileContent output;
                ResourceHeader header;
                if (file.IsProject)
                {
                    var template = files.FirstOrDefault(f => !f.IsProject && f.Occluders.Boxes.Count > 0)
                        ?? throw new InvalidDataException(L("aucun fichier d'occlusion du jeu utilisable comme modèle"));
                    var source = content.ReadFile(template.GamePath) ?? throw new InvalidDataException(L("modèle introuvable"));
                    header = content.GetResourceHeader(template.GamePath) ?? throw new InvalidDataException(L("en-tête du modèle introuvable"));
                    output = writer.BuildOccluders(source, Path.GetFileNameWithoutExtension(name), boxes);
                }
                else
                {
                    var source = file.Source ?? content.ReadFile(file.GamePath) ?? throw new InvalidDataException(L("fichier du jeu introuvable"));
                    header = content.GetResourceHeader(file.GamePath) ?? throw new InvalidDataException(L("en-tête de ressource introuvable"));
                    output = writer.WriteOccluders(source, boxes, triangles);
                }
                var bytes = ResourceFile.Write(header with { SystemFlags = (header.SystemFlags & 0xF0000000) | output.SystemPageFlags }, output.Content);

                // Read back: as many boxes and triangles as expected.
                var check = writer.ReadOccluders(ResourceFile.Read(bytes).Content);
                if (check.Boxes.Count != boxes.Count || check.Models.Sum(m => m.TriangleCount) != expectedTriangles)
                    throw new InvalidDataException(L("vérification échouée"));

                batch.Write(Path.Combine(folder, name), bytes);
                written.Add(name);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                report.Errors.Add($"{name} : {ex.Message}");
            }
        }
    }

    private static bool Same(OccluderFileCut cut, OccluderMapFile file) =>
        string.Equals(cut.GamePath, file.GamePath, StringComparison.OrdinalIgnoreCase);
}
