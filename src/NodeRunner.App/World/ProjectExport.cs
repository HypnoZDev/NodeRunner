using NodeRunner.Data.Hashing;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// One export of the project (FiveM resource or single-player pack), apart from the window that asks for it: which cuts
// go in, whether the check allows it, the files written and the text shown afterwards.
internal static class ProjectExport
{
    // Check: the check before export and whether it was made for the project as it is now (its cuts could otherwise
    // remove collision or occlusion that is still needed). Unticked: collision and occluder files left out, by name.
    public sealed record Request(string Target, string Name, bool Solo, ExportChecker.Result? Check, bool CheckIsCurrent,
        IReadOnlySet<string> UntickedCollisions, IReadOnlySet<string> UntickedOccluders);

    // Folder: what "Open the folder" shows (null when nothing usable was written). Summary: the files, for a notice.
    // Scan / ReportPath: the exported resource read back as FiveM will read it, and its report. Refused: nothing was
    // tried (the check is not up to date).
    public sealed record Outcome(bool Success, string Text, string? Folder, string Summary, ResourceScan.Result? Scan = null,
        string? ReportPath = null, bool Refused = false);

    public const string ReportName = "rapport-export.md";

    public static List<CollisionFileCut> SelectedCuts(ExportChecker.Result? check, IReadOnlySet<string> unticked) =>
        check?.CollisionCuts.Where(c => !unticked.Contains(c.FileName)).ToList() ?? [];

    public static List<OccluderFileCut> SelectedOcclusionCuts(ExportChecker.Result? check, IReadOnlySet<string> unticked) =>
        check?.OcclusionCuts.Where(c => !unticked.Contains(c.FileName)).ToList() ?? [];

    public static Outcome Run(AppState state, Request request)
    {
        var maps = state.MapsToExport;
        if (maps.Count > 0 && (request.Check is null || !request.CheckIsCurrent))
        {
            string refused = L("La vérification avant export n'est pas à jour : attends qu'elle se termine, puis exporte à nouveau.");
            return new Outcome(false, refused, null, refused, Refused: true);
        }
        var pathAreas = state.PathAreasToSave;
        var cuts = SelectedCuts(request.Check, request.UntickedCollisions);
        var occlusion = SelectedOcclusionCuts(request.Check, request.UntickedOccluders);
        var report = request.Solo
            ? SoloPackExporter.Export(state.World, maps, pathAreas, request.Name, request.Target, cuts, occlusion, state.CollisionEdits,
                state.OccluderFileName, state.InteriorFilesToExport, state.SaveFolder, out var copied, out var fromLibrary, state.AudioEdits)
            : ResourceExporter.Export(state.World, maps, pathAreas, request.Target, cuts, occlusion, state.CollisionEdits,
                state.OccluderFileName, state.InteriorFilesToExport, state.SaveFolder, out copied, out fromLibrary, state.NavMeshEdits, state.NavMeshSource,
                state.GrassEdits, state.GrassFileName, state.WaterXmlToExport, state.TrainTracksToExport, state.AudioEdits);

        var occluderNames = state.OccluderEdits.StreamFileNames.Concat(occlusion.Select(c => c.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int collisionFiles = report.Saved.Count(f => f.EndsWith(".ybn", StringComparison.OrdinalIgnoreCase));
        int pathFiles = report.Saved.Count(f => f.EndsWith(".ynd", StringComparison.OrdinalIgnoreCase));
        int occlusionFiles = report.Saved.Count(occluderNames.Contains);
        int typeFiles = report.Saved.Count(f => f.EndsWith(".ytyp", StringComparison.OrdinalIgnoreCase));
        int navMeshFiles = report.Saved.Count(f => f.EndsWith(".ynv", StringComparison.OrdinalIgnoreCase));
        int audioFiles = report.Saved.Count(f => f.EndsWith(".ymt", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".dat151.rel", StringComparison.OrdinalIgnoreCase));
        var extra = new List<string>();
        if (typeFiles > 0)
            extra.Add(L($"{typeFiles} intérieur(s) .ytyp"));
        if (collisionFiles > 0)
            extra.Add(L($"{collisionFiles} collision(s) .ybn"));
        if (navMeshFiles > 0)
            extra.Add(L($"{navMeshFiles} tuile(s) de navmesh .ynv"));
        if (occlusionFiles > 0)
            extra.Add(L($"{occlusionFiles} YMAP d'occlusion"));
        if (pathFiles > 0)
            extra.Add(L($"{pathFiles} pathnodes .ynd"));
        if (audioFiles > 0)
            extra.Add(L($"{audioFiles} fichier(s) audio d'intérieur"));
        if (!state.AudioEdits.IsEmpty)
            extra.Add(L($"{state.AudioEdits.Count} zone(s) audio"));
        if (!request.Solo && state.WaterXmlToExport is not null)
            extra.Add(L("l'eau (water.xml)"));
        if (!request.Solo && state.TrainTracksToExport is { } trainTracks)
            extra.Add(L($"{trainTracks.Count} voie(s) ferrée(s)"));
        if (copied.Count > 0)
            extra.Add(L($"{copied.Count} fichier(s) du projet"));
        if (fromLibrary.Count > 0)
            extra.Add(L($"{fromLibrary.Count} fichier(s) de la bibliothèque"));
        string extraText = extra.Count > 0 ? $" et {string.Join(" et ", extra)}" : "";
        int mapFiles = report.Saved.Count - collisionFiles - occlusionFiles - pathFiles - typeFiles - audioFiles - navMeshFiles;
        string summary = $"{mapFiles} YMAP{extraText}";

        if (report.Errors.Count > 0)
            return new Outcome(false, L($"Échec de l'export : {string.Join(" ; ", report.Errors)}"),
                report.Saved.Count > 0 && !request.Solo ? request.Target : null, summary);

        string text = L($"{mapFiles} YMAP{extraText} exporté(s) dans {request.Target}")
            + (report.Kept.Count > 0
                ? L($". Fichiers d'un ancien export gardés (retire-les s'ils ne servent plus) : {string.Join(", ", report.Kept.Take(8))}{(report.Kept.Count > 8 ? "..." : "")}")
                : "");
        if (request.Solo)
            return new Outcome(true, text, Path.GetDirectoryName(request.Target), summary);
        if (ResourceScan.Resource(state.World, request.Target) is not { } scan)
            return new Outcome(true, text, request.Target, summary);
        string scanText = ResourceScan.Report(L($"Export « {request.Name} »"), request.Target, scan, [], state.World.Names ?? new HashNames());
        string? path = ResourceScan.Write(state.Project?.Folder ?? Path.GetTempPath(),
            state.Project is null ? $"noderunner-export-{request.Name}.md" : ReportName, scanText);
        return new Outcome(true, text, request.Target, summary, scan, path);
    }
}
