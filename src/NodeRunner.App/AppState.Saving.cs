using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    // Map files to write when saving: those changed in this session (even if the change was undone since, so that a
    // file saved earlier is put back) and those saved before.
    // Read every frame by the status bar: computed again only when the history, the saved maps or the map list change
    // (every change, local or from an Online session, goes through the history).
    public IReadOnlyList<MapData> MapsToSave
    {
        get
        {
            var history = History; // Also forgets the saved maps of a previous map loading.
            if (_savedMapsLibrary != World.Maps)
            {
                _savedMaps.Clear();
                _savedMapsRevision++;
                _savedMapsLibrary = World.Maps;
            }
            var key = (World.Maps, history.Version, _savedMapsRevision, World.Maps?.Maps.Count ?? 0);
            if (_mapsToSave is { } cached && cached.Key == key)
                return cached.Maps;
            var maps = ComputeMapsToSave(history);
            _mapsToSave = (key, maps);
            return maps;
        }
    }

    private ((MapLibrary?, int, int, int) Key, IReadOnlyList<MapData> Maps)? _mapsToSave;

    // Changed whenever the set of maps saved in this session changes (or a save marks maps as saved).
    private int _savedMapsRevision;

    private IReadOnlyList<MapData> ComputeMapsToSave(EditHistory history)
    {
        {
            var maps = history.All
                .SelectMany(e => e.Entities)
                .Where(entity => entity.Interior is null).Select(entity => entity.Map)
                // The project's maps placing an interior whose portals changed: the instance stores its number of exits.
                .Concat(history.All.OfType<IInteriorEdit>().Select(e => e.Interior.Map).Where(m => m is { IsCustom: true }))
                .Concat(history.All.OfType<ICarGeneratorEdit>().Select(e => e.Map))
                .Concat(history.All.OfType<ITimecycleEdit>().Select(e => e.Map))
                // Both files of a light: a moved light also changes the boxes of its lodlights file.
                .Concat(history.All.OfType<ILodLightEdit>().SelectMany(e => e.Lod is { } lod ? [e.Distant, lod] : new[] { e.Distant }))
                .OfType<MapData>()
                .Concat(_savedMaps)
                .Distinct()
                .ToList();
            var listed = maps.ToHashSet();

            // Deleting objects renumbers the ones left in their map: the maps whose objects point to them (to their
            // lower-detail parent) are rewritten too, with the new numbers.
            if (World.Maps is { } library)
            {
                var deletedIn = history.All.OfType<DeleteEdit>().SelectMany(d => d.Entities).Select(e => e.Map).ToHashSet();
                var withDeletions = maps.Where(m => deletedIn.Contains(m) || m.Entities.Any(e => e.IsDeleted)).ToList();
                var children = withDeletions.SelectMany(library.ChildMaps).Where(m => !listed.Contains(m)).Distinct().ToList();
                maps.AddRange(children);
                listed.UnionWith(children);

                // Their parent maps too when a simplified model lost children (now or in an earlier session): the number of
                // children it declares is rewritten, otherwise the game shows it even up close. Up to the coarsest level.
                var edited = maps.Concat(library.Maps.Where(m => m.IsSaved)).Distinct().ToList();
                while (edited.Count > 0)
                {
                    var parents = edited.Select(library.ParentMap).OfType<MapData>().Distinct()
                        .Where(p => !listed.Contains(p) && MapLibrary.HasLostChildren(p)).ToList();
                    maps.AddRange(parents);
                    listed.UnionWith(parents);
                    edited = parents;
                }
            }
            return maps.AsReadOnly();
        }
    }

    public ModelViewer Viewer { get; } = new();

    // The model open in the workshop tab (the viewer above stays a catalogue).
    public ModelViewer WorkshopViewer { get; } = new();

    // The ped of the ped viewer tab.
    public ModelViewer PedViewer { get; } = new();

    // The plaque of Create > Prop from an image, seen from the front (its face looks towards -Y).
    public ModelViewer ImagePropViewer { get; } = new() { Home = (-0.45f, -0.12f) };

    // The game cutscene played on the map (cutscene viewer).
    public CutscenePlayer Cutscenes { get; } = new();
    public RecordingPlayer Recordings { get; } = new();

    // The car or walker sent along the road network from a node, to test its links.
    public PathTestDrive PathTest { get; } = new();

    // The car drawn on the selected parking spot.
    public CarGeneratorPreview SpotPreview { get; } = new();

    public ScenarioPreview ScenarioPreview { get; } = new();

    public ScenarioLife ScenarioLife { get; } = new();

    // Play mode: a ped walked on the map. PlayRequest: started by the main form at the next frame (it needs the
    // centre of the 3D view).
    public PlayMode Play { get; } = new();

    public bool PlayRequest { get; set; }

    // The game's side of play mode (walker, clips, collision); null in a game play mode does not know yet.
    public IPlayGame? PlayGame => IsOtherGame || !Features.Play ? null : _gta5Play ??= new Gta5PlayGame(World, () => CollisionEdits);

    private Gta5PlayGame? _gta5Play;

    // Clips played by the peds of the selected point and of the simulation.
    public ScenarioClips ScenarioClips { get; } = new();

    // Map files of a FiveM export: those to save, plus the saved versions taken back when the map was loaded
    // (modified in an earlier session).
    // Those of the other open projects are left out: each project is exported on its own.
    public IReadOnlyList<MapData> MapsToExport =>
        MapsToSave.Concat(World.Maps?.Maps.Where(m => m.IsSaved) ?? []).Distinct()
            .Where(m => ExtraProjects.Count == 0 || SaveOwner(m) is null).ToList();

    // Changes whenever what an export would write may have changed (an edit, undo or redo, collisions, occlusion, roads,
    // scenarios, lights, another map or project loaded): a check made for another stamp no longer describes the export.
    public ExportStamp CurrentExportStamp => new(World.Maps, World.PathNetwork, World.Scenarios, CollisionEdits, Project?.Folder,
        SaveFolder, ExtraProjects.Count, History.Version, CollisionEdits.Revision, NodeRunner.App.World.OccluderMaps.Revision,
        World.PathNetwork?.Revision ?? 0, World.Scenarios?.Revision ?? 0, MapData.LodLightRevision, MapData.CarGeneratorRevision,
        MapData.TimecycleRevision, ProjectFileCount);

    public readonly record struct ExportStamp(object? Library, object? Roads, object? Scenarios, object? Collisions,
        string? Project, string? SaveFolder, int ExtraProjects, int History, int CollisionRevision, int OccluderRevision,
        int RoadRevision, int ScenarioRevision, int LodLightRevision, int CarGeneratorRevision, int TimecycleRevision, int ProjectFiles);

    // The open project a map is saved into: the one it was loaded from; for a map not saved before (a lower-detail map
    // rewritten after a deletion...), the one of a related map; null for the active project.
    private MapProject? SaveOwner(MapData map)
    {
        if (ExtraProjects.Count == 0)
            return null;
        if (ExtraProjectOf(map) is { } owner)
            return owner;
        if (map.IsSaved || World.Maps is not { } library)
            return null;
        if (library.ParentMap(map) is { } parent && ExtraProjectOf(parent) is { } parentOwner)
            return parentOwner;
        var children = library.ChildMaps(map).ToList();
        for (int depth = 0; depth < 4 && children.Count > 0; depth++)
        {
            if (children.Select(ExtraProjectOf).OfType<MapProject>().FirstOrDefault() is { } childOwner)
                return childOwner;
            children = children.SelectMany(library.ChildMaps).ToList();
        }
        return null;
    }

    private readonly HashSet<MapData> _savedMaps = [];
    private MapLibrary? _savedMapsLibrary;

    public (string Text, bool Success, DateTime Time)? LastSave
    {
        get => _lastSave;
        private set
        {
            _lastSave = value;
            if (value is { } save)
                KeepInNoticeHistory(new AppNotice(save.Text, !save.Success, save.Time, null));
        }
    }
    private (string Text, bool Success, DateTime Time)? _lastSave;

    // Road network files to write when saving (and exporting): areas changed since the map was loaded, and those taken
    // back from the project.
    public IReadOnlyList<int> PathAreasToSave => World.PathNetwork is { } network
        ? network.ChangedAreas.Concat(network.SavedAreas).Distinct().Order().ToList()
        : [];

    // Archetype files (.ytyp) to write when saving: those of the interiors whose objects were moved in this session.
    public IReadOnlyList<string> InteriorFilesToSave => World.Maps is { } library
        ? History.All.SelectMany(e => e.Entities).Select(e => e.Interior).OfType<MapEntity>()
            .Concat(History.All.OfType<IInteriorEdit>().Select(e => e.Interior))
            .Select(i => library.GetArchetypeFile(i.ArchetypeHash)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        : [];

    // Archetype files of a FiveM export: those to save, plus the project's versions taken back when the map was loaded.
    public IReadOnlyList<string> InteriorFilesToExport => World.Maps is { } library
        ? InteriorFilesToSave.Concat(ProjectInteriorFiles(library)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => ExtraProjectOfFile(f) is null).ToList()
        : [];

    private (MapLibrary Library, List<string> Files)? _projectInteriorFiles;

    // The interiors' archetype files taken from the project's stream folder when the map was loaded.
    private List<string> ProjectInteriorFiles(MapLibrary library)
    {
        if (_projectInteriorFiles is not { } cached || cached.Library != library)
        {
            var files = library.GetInteriorArchetypeHashes().Select(library.GetArchetypeFile).OfType<string>()
                .Where(p => p.StartsWith(Data.FileSystem.GameContent.LooseFilesRoot + "\\", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _projectInteriorFiles = cached = (library, files);
        }
        return cached.Files;
    }

    // Scenario region files (.ymt) to write when saving: changed since loading, or taken back from the project.
    public IReadOnlyList<Data.Scenarios.ScenarioRegion> ScenarioRegionsToSave => World.Scenarios?.RegionsToSave.ToList() ?? [];

    public int PendingSaveCount => MapsToSave.Count + PathAreasToSave.Count + ScenarioRegionsToSave.Count + InteriorFilesToSave.Count + (CollisionsPending ? Math.Max(1, CollisionEdits.Files.Count) : 0)
        + (OccludersPending ? Math.Max(1, OccluderEdits.StreamFileNames.Count()) : 0)
        + (NavMeshPending ? Math.Max(1, NavMeshEdits.Tiles.Count) : 0)
        + (GrassPending ? Math.Max(1, GrassEdits.Files.Count) : 0)
        + (WaterPending ? 1 : 0)
        + (TrainsPending ? 1 : 0)
        + (AudioPending ? 1 : 0);

    // Occluder changes not written to the project yet.
    public bool OccludersPending => OccluderMaps.HasUnsavedChanges(World);

    // The occluder changes as they would be saved now.
    public OccluderEdits OccluderEdits => OccluderMaps.Capture(World, OccluderFileName);

    // The project's occluder changes (occlusion.json next to projet.json), put back at the next map loading.
    private void LoadOccluderEdits()
    {
        var edits = OccluderEdits.Empty;
        try
        {
            edits = OccluderEdits.Load(Project?.Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            Diagnostics.ErrorLog.Add(L("Projet"), L($"{OccluderEdits.FileName} illisible : {ex.Message}"), ex);
        }
        OccluderMaps.UseSaved(edits);
        World.OccluderFileNames = edits.StreamFileNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Writes occlusion.json and the changed occluder map files into the stream folder (files no longer changed are removed).
    private void SaveOccluderEdits(string stream, MapFileSaver.Report report)
    {
        // Occluder map files and occlusion.json change together or not at all.
        var batch = new FileBatch();
        if (PlanOccluderEdits(stream, report, batch) is not { } planned)
            return;
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{OccluderEdits.FileName} : {ex.Message}");
            return;
        }
        report.Saved.AddRange(planned.Written);
        OccluderMaps.MarkSaved(planned.Edits);
        World.OccluderFileNames = planned.Written.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // What SaveOccluderEdits writes, added to batch; null when a file could not be built (reported).
    private (List<string> Written, OccluderEdits Edits)? PlanOccluderEdits(string stream, MapFileSaver.Report report, FileBatch batch)
    {
        if (Project is not { } project)
            return null;
        var edits = OccluderEdits;
        int errors = report.Errors.Count;
        // The project's own version of a game's occluder file (from an imported mapping) is kept before being written over.
        foreach (var changed in OccluderMaps.Get(World).Where(f => f.Source is not null && f.HasChanges))
        {
            string current = Path.Combine(stream, changed.FileName);
            if (OccluderMaps.OriginalPath(stream, changed.FileName) is { } original && File.Exists(current))
                batch.CopyIfMissing(current, original);
        }
        var written = OccluderFileSaver.Plan(World, [], OccluderFileName, stream, report, batch);
        if (report.Errors.Count > errors)
            return null;
        foreach (var old in OccluderMaps.Saved.StreamFileNames.Except(written, StringComparer.OrdinalIgnoreCase))
        {
            // No change left: the project's own version comes back, or the game's file is used again.
            string path = Path.Combine(stream, old);
            if (OccluderMaps.OriginalPath(stream, old) is { } original && File.Exists(original))
                batch.MoveOver(original, path);
            else
                batch.Delete(path);
        }
        string file = Path.Combine(project.Folder, OccluderEdits.FileName);
        if (edits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, edits.ToJson());
        return (written, edits);
    }

    // Collision changes not written to the project yet.
    public bool CollisionsPending => CollisionEdits.Revision != _savedCollisionRevision;

    private int _savedCollisionRevision;

    private const string CollisionEditsFileName = Data.Collisions.CollisionEdits.FileName;

    // The project's collision changes (collisions.json next to projet.json); none without a project.
    private void LoadProjectEdits()
    {
        LoadOccluderEdits();
        LoadNavMeshEdits();
        LoadGrassEdits();
        LoadWaterEdits();
        LoadTrainEdits();
        LoadAudioEdits();
        CollisionEdits = new Data.Collisions.CollisionEdits();
        if (Project is { } project && Path.Combine(project.Folder, CollisionEditsFileName) is var file && File.Exists(file))
        {
            try
            {
                CollisionEdits = Data.Collisions.CollisionEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{CollisionEditsFileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedCollisionRevision = CollisionEdits.Revision;
        SelectCollision([], CollisionSelectMode.Replace);
    }

    // Writes collisions.json and the changed .ybn files into the stream folder (files no longer changed are removed).
    private void SaveCollisionEdits(string stream, MapFileSaver.Report report)
    {
        // The .ybn files and collisions.json change together or not at all.
        var batch = new FileBatch();
        if (PlanCollisionEdits(stream, report, batch) is not { } names)
            return;
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{CollisionEditsFileName} : {ex.Message}");
            return;
        }
        report.Saved.AddRange(names);
    }

    // What SaveCollisionEdits writes, added to batch: the .ybn names; null when a file could not be built (reported).
    private List<string>? PlanCollisionEdits(string stream, MapFileSaver.Report report, FileBatch batch)
    {
        if (Project is not { } project)
            return null;
        string file = Path.Combine(project.Folder, CollisionEditsFileName);
        try
        {
            if (File.Exists(file))
            {
                var before = Data.Collisions.CollisionEdits.FromJson(File.ReadAllText(file));
                var projectFiles = World.ProjectFiles;
                PlanCollisionRemovals(before.Files.Keys, p => CollisionEdits.For(p) is not null,
                    p => projectFiles?.StreamFileOf(p), own => projectFiles!.OriginalOf(own), stream, batch, before.IsCreated);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            report.Errors.Add($"{CollisionEditsFileName} : {ex.Message}");
            return null;
        }
        int errors = report.Errors.Count;
        var names = CollisionFileSaver.Plan(World, CollisionEdits, [], stream, report, batch);
        if (report.Errors.Count > errors)
            return null;
        if (CollisionEdits.Files.Count == 0)
            batch.Delete(file);
        else
            batch.WriteText(file, CollisionEdits.ToJson());
        return names;
    }

    // Everything Ctrl+S would write now, gathered in a batch without touching the project (the rescue copy, when the
    // changes cannot be replayed one by one). Null when a file could not be built (reported) or without a project.
    internal FileBatch? PlanRescue(string work, MapFileSaver.Report report)
    {
        if (SaveFolder is not { } folder || Project is null)
            return null;
        var batch = new FileBatch();
        int errors = report.Errors.Count;
        int part = 0;
        // The writers that only write into a folder do it in a work folder; their files are then taken into the batch.
        void Take(string written, string target)
        {
            if (!Directory.Exists(written))
                return;
            foreach (var file in Directory.EnumerateFiles(written, "*", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    batch.Write(Path.Combine(target, Path.GetRelativePath(written, file)), File.ReadAllBytes(file));
            }
        }
        string Next() => Path.Combine(work, (part++).ToString());

        foreach (var group in MapsToSave.GroupBy(SaveOwner))
        {
            string written = Next();
            var saved = MapFileSaver.Save(World, group, written, markSaved: false);
            report.Errors.AddRange(saved.Errors);
            Take(written, group.Key?.StreamFolder ?? folder);
        }
        string roads = Next();
        PathFileSaver.Save(World, PathAreasToSave, roads, report, markSaved: false);
        Take(roads, folder);
        string scenarios = Next();
        ScenarioFileSaver.Save(World, ScenarioRegionsToSave, scenarios, report, markSaved: false);
        Take(scenarios, folder);
        foreach (var group in InteriorFilesToSave.GroupBy(ExtraProjectOfFile))
        {
            string written = Next();
            InteriorFileSaver.Save(World, group, written, report);
            Take(written, group.Key?.StreamFolder ?? folder);
        }
        if (CollisionsPending)
            PlanCollisionEdits(folder, report, batch);
        if (NavMeshPending)
            PlanNavMeshEdits(folder, report, batch);
        if (GrassPending)
            PlanGrassEdits(folder, report, batch);
        if (WaterPending)
            PlanWaterEdits(batch);
        if (TrainsPending)
            PlanTrainEdits(batch);
        if (AudioPending)
            PlanAudioEdits(batch);
        if (OccludersPending)
            PlanOccluderEdits(folder, report, batch);
        return report.Errors.Count > errors ? null : batch;
    }

    // The .ybn files saved before whose changes were all undone: a file of the imported mapping gets its first version
    // back (ownOf: its file in the project, originalOf: where that first version is kept); a game's file is no longer
    // needed in the stream folder; a file made by NodeRunner (wasCreated) goes.
    internal static void PlanCollisionRemovals(IEnumerable<string> savedBefore, Func<string, bool> stillEdited,
        Func<string, string?> ownOf, Func<string, string> originalOf, string stream, FileBatch batch, Func<string, bool>? wasCreated = null)
    {
        foreach (var path in savedBefore.Where(p => !stillEdited(p)))
        {
            if (wasCreated?.Invoke(path) == true)
            {
                batch.Delete(ownOf(path) ?? Path.Combine(stream, Path.GetFileName(path)));
                continue;
            }
            if (ownOf(path) is { } own)
            {
                string original = originalOf(own);
                if (File.Exists(original))
                    batch.MoveOver(original, own);
                continue;
            }
            batch.Delete(Path.Combine(stream, Path.GetFileName(path)));
        }
    }

    // "2 YMAP", "2 YMAP, 1 YND".
    public string PendingSaveText => FilesText(MapsToSave.Count, PathAreasToSave.Count)
        + (InteriorFilesToSave.Count is var interiors and > 0 ? L($", {interiors} YTYP") : "")
        + (ScenarioRegionsToSave.Count is var scenarios and > 0 ? L($", {scenarios} YMT") : "")
        + (CollisionsPending ? L($", {CollisionEdits.Files.Count} YBN") : "")
        + (OccludersPending ? L($", {OccluderEdits.StreamFileNames.Count()} YMAP d'occlusion") : "")
        + (NavMeshPending ? L($", {NavMeshEdits.Tiles.Count} YNV") : "")
        + (GrassPending ? L($", {GrassEdits.Files.Count} YMAP d'herbe") : "")
        + (WaterPending ? L(", eau") : "")
        + (TrainsPending ? L(", voies ferrées") : "")
        + (AudioPending ? L(", zones audio") : "");

    public static string FilesText(int maps, int paths) =>
        paths == 0 ? $"{maps} YMAP" : maps == 0 ? $"{paths} YND" : L($"{maps} YMAP, {paths} YND");

    public void SaveMaps()
    {
        if (Online.IsGuest)
        {
            LastSave = (L("Session Online : seul l'hôte enregistre le projet."), false, DateTime.Now);
            return;
        }
        if (SaveFolder is not { } folder)
            return;
        var maps = MapsToSave;
        var paths = PathAreasToSave;
        var scenarioRegions = ScenarioRegionsToSave;
        bool collisions = CollisionsPending;
        bool occluders = OccludersPending;
        bool navMesh = NavMeshPending;
        bool grass = GrassPending;
        bool water = WaterPending;
        bool trains = TrainsPending;
        bool audio = AudioPending;
        var interiorFiles = InteriorFilesToSave;
        if (maps.Count == 0 && paths.Count == 0 && scenarioRegions.Count == 0 && !collisions && !occluders && !navMesh && !grass && !water && !trains && !audio && interiorFiles.Count == 0)
            return;
        // Each file goes back to the open project it was loaded from.
        var report = new MapFileSaver.Report([], []);
        try
        {
            foreach (var group in maps.GroupBy(SaveOwner))
            {
                var saved = MapFileSaver.Save(World, group, group.Key?.StreamFolder ?? folder);
                report.Saved.AddRange(saved.Saved);
                report.Errors.AddRange(saved.Errors);
                // Matched within its own project: a map of the same name saved in another one says nothing about it.
                var names = saved.Saved.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var map in group.Where(m => m.FilePath is { } p && names.Contains(Path.GetFileName(p))))
                    _savedMaps.Add(map);
                _savedMapsRevision++;
            }
            PathFileSaver.Save(World, paths, folder, report);
            ScenarioFileSaver.Save(World, scenarioRegions, folder, report);
            foreach (var group in interiorFiles.GroupBy(ExtraProjectOfFile))
                InteriorFileSaver.Save(World, group, group.Key?.StreamFolder ?? folder, report);
            if (collisions)
                SaveCollisionEdits(folder, report);
            if (occluders)
                SaveOccluderEdits(folder, report);
            if (navMesh)
                SaveNavMeshEdits(folder, report);
            if (grass)
                SaveGrassEdits(folder, report);
            if (water)
                SaveWaterEdits(report);
            if (trains)
                SaveTrainEdits(report);
            if (audio)
                SaveAudioEdits(report);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unexpected error in a writer: reported like the others, the changes stay in memory to be saved again.
            report.Errors.Add(L($"erreur inattendue ({ex.GetType().Name}) : {ex.Message}"));
            Diagnostics.ErrorLog.Add(L("Enregistrement"), ex);
        }
        if (report.Errors.Count == 0)
        {
            _savedCollisionRevision = CollisionEdits.Revision;
            _savedNavMeshRevision = NavMeshEdits.Revision;
            _savedGrassRevision = GrassEdits.Revision;
            _savedWaterRevision = WaterEdits.Revision;
            _savedTrainRevision = TrainEdits.Revision;
            _savedAudioRevision = AudioEdits.Revision;
            History.MarkSaved();
            int pathFiles = report.Saved.Count(f => f.EndsWith(".ynd", StringComparison.OrdinalIgnoreCase));
            int typeFiles = report.Saved.Count(f => f.EndsWith(".ytyp", StringComparison.OrdinalIgnoreCase));
            int scenarioFiles = report.Saved.Count(f => f.EndsWith(".ymt", StringComparison.OrdinalIgnoreCase));
            int navMeshFiles = report.Saved.Count(f => f.EndsWith(".ynv", StringComparison.OrdinalIgnoreCase));
            string text = FilesText(report.Saved.Count - pathFiles - typeFiles - scenarioFiles - navMeshFiles, pathFiles) + (typeFiles > 0 ? L($", {typeFiles} YTYP") : "")
                + (scenarioFiles > 0 ? L($", {scenarioFiles} YMT") : "") + (navMeshFiles > 0 ? L($", {navMeshFiles} YNV") : "");
            if (water)
                text = report.Saved.Count == 0 ? L("Eau") : text + L(", eau");
            if (trains)
                text = report.Saved.Count == 0 && !water ? L("Voies ferrées") : text + L(", voies ferrées");
            if (audio)
                text = report.Saved.Count == 0 && !water && !trains ? L("Zones audio") : text + L(", zones audio");
            LastSave = (ExtraProjects.Count > 0
                ? L($"{text} enregistré(s) dans les projets ouverts")
                : L($"{text} enregistré(s) dans le projet « {Project!.Name} »"), true, DateTime.Now);
            RememberProjectSpot();
            SaveSettings();
        }
        else
        {
            LastSave = (L($"Échec de l'enregistrement : {string.Join(" ; ", report.Errors)}"), false, DateTime.Now);
            Diagnostics.ErrorLog.Add(L("Enregistrement"), string.Join(" ; ", report.Errors));
        }
    }
}
