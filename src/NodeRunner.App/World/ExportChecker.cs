using NodeRunner.Data.Collisions;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Maps;
using NodeRunner.Data.Paths;
using NodeRunner.Data.Scenarios;
using System.Numerics;
using NodeRunner.Editor;

namespace NodeRunner.App.World;

// One line of the check before an export: a problem (or a remark), the objects or files concerned, and what to do.
// Merge: the other versions of the same map file whose changes can be taken into ours. Occluders: the box of each
// detail line, shown on click. Entities / PathNodes: the object or road node of each detail line, selected on click.
internal sealed record ExportCheckItem(bool IsProblem, string Title, IReadOnlyList<string> Details, string? Advice = null,
    IReadOnlyList<MapConflict>? Merge = null, IReadOnlyList<OccluderSelection>? Occluders = null,
    IReadOnlyList<MapEntity>? Entities = null, IReadOnlyList<PathNode>? PathNodes = null,
    IReadOnlyList<ScenarioPoint>? ScenarioPoints = null, IReadOnlyList<MapEntity>? NewGuids = null,
    IReadOnlyList<MapEntity>? LodLinksToCut = null);

// Checks a FiveM export before it is written: map files also shipped by another resource of the server or modified by
// another project (FiveM loads only one of them), deleted scenery whose collision stays in the game, deleted objects
// still seen from far away.
internal static partial class ExportChecker
{
    private const int MaxDetails = 12;

    // What the check needs, taken on the interface thread (the maps can change while the check runs).
    public sealed record Input(
        List<(string FileName, string? GamePath, bool IsCustom, List<MapEntity> Kept)> Maps,
        List<string> StillSeenFromFar,
        string? ExportFolder,
        string ResourceName,
        List<(string Name, string StreamFolder)> OtherProjects,
        bool RemoveGround = false,
        IReadOnlyList<int>? PathAreas = null,
        IReadOnlyList<ExportChecker.PointCopy>? Scenarios = null,
        IReadOnlyList<ExportChecker.NodeCopy>? Nodes = null,
        // For each map of Maps: all its objects (deleted ones too, to recognise them) and whether it was loaded from the
        // game's file (not a saved version), so that the objects' SourceIndex is their index in it.
        IReadOnlyList<(List<MapEntity> All, bool FromGameFile)>? Sources = null,
        // The project's own files shipped as they are (models, textures, collisions...): full paths.
        IReadOnlyList<string>? ProjectFiles = null,
        // Broken links between objects and their simplified version (LOD), found on the interface thread.
        IReadOnlyList<LodChainCheck.Issue>? LodIssues = null);

    // Scenario points and road nodes as they are when the check starts (the check runs in the background).
    public sealed record PointCopy(ScenarioPoint Point, Vector3 Position, ScenarioCategory Category, string? TypeName, bool Changed);

    public sealed record NodeCopy(PathNode Node, Vector3 Position, bool Changed);

    public sealed record Result(List<ExportCheckItem> Items, string Summary, List<CollisionFileCut> CollisionCuts, List<OccluderFileCut> OcclusionCuts);

    public static Input Prepare(AppState state)
    {
        var names = state.World.Names ?? new HashNames();
        var maps = new List<(string, string?, bool, List<MapEntity>)>();
        var sources = new List<(List<MapEntity>, bool)>();
        var stillSeen = new List<string>();
        foreach (var map in state.MapsToExport)
        {
            if (map.FilePath is not { } path)
                continue;
            maps.Add((Path.GetFileName(path), map.IsCustom ? null : path, map.IsCustom, map.KeptEntities.ToList()));
            sources.Add((map.Entities.ToList(), !map.IsSaved));
            // Deleted in this session while their simplified model stays (it also stands for other objects).
            foreach (var entity in map.Entities)
            {
                if (entity.IsDeleted && entity.Parent is { IsDeleted: false })
                    stillSeen.Add($"{names.Describe(entity.ArchetypeHash)} ({Path.GetFileName(path)})");
            }
        }

        var others = new List<(string, string)>();
        string? current = state.Project?.Folder;
        foreach (string folder in state.Settings.RecentProjects)
        {
            if (current is not null && string.Equals(Path.GetFullPath(folder), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
                continue;
            string name = Path.GetFileName(folder.TrimEnd('\\', '/'));
            try
            {
                if (MapProject.Exists(folder))
                    name = MapProject.Load(folder).Name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                // Unreadable project file: the folder name is enough.
            }
            others.Add((name, Path.Combine(folder, FiveMResource.StreamFolderName)));
        }
        var scenarios = state.World.Scenarios?.AllPoints
            .Select(p => new PointCopy(p, p.Position, p.Category, p.TypeName, p.IsMovedOrAdded)).ToList();
        var nodes = state.World.PathNetwork?.Areas.SelectMany(a => a.Nodes)
            .Select(n => new NodeCopy(n, n.Position, n.IsMovedOrAdded)).ToList();
        var lodIssues = state.World.Maps is { } library
            ? state.MapsToExport.SelectMany(m => LodChainCheck.Check(m, library.ParentMap(m))).ToList()
            : [];
        return new Input(maps, stillSeen, state.ExportFolder, state.ExportResourceName, others, PathAreas: state.PathAreasToSave,
            Scenarios: scenarios, Nodes: nodes, Sources: sources, ProjectFiles: ResourceExporter.ProjectFiles(state.SaveFolder), LodIssues: lodIssues);
    }

    public static Result Run(Input input, WorldLoader world)
    {
        var items = new List<ExportCheckItem>();
        var names = world.Names ?? new HashNames();
        // Occluder map files of the game changed by hand ship like the other map files.
        var fileNames = input.Maps.Select(m => m.FileName)
            .Concat(OccluderMaps.Get(world).Where(f => f.HasChanges).Select(f => f.FileName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // The other shipped files a resource can also ship: modified road files and the project's own files.
        var mapNames = fileNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ownFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in input.ProjectFiles ?? [])
            ownFiles.TryAdd(Path.GetFileName(file), file);
        fileNames = fileNames.Concat((input.PathAreas ?? []).Select(PathNetwork.FileName)).Concat(ownFiles.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // A copy identical to the project's file (the same prop pack in two resources) changes nothing in game.
        List<MapConflict> Differing(IEnumerable<MapConflict> found) =>
            found.Where(c => !ownFiles.TryGetValue(c.FileName, out var own) || !SameContent(own, c.Path)).ToList();
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Same map file elsewhere: in the server's resources, then in the user's other projects.
        int scanned = 0;
        string? scanRoot = null;
        var ownFolders = new List<string>();
        string summary;
        if (input.ExportFolder is { } exportFolder && Directory.Exists(exportFolder))
        {
            string root = scanRoot = ConflictScanner.ScanRoot(exportFolder);
            string target = Path.Combine(exportFolder, input.ResourceName);
            if (ConflictScanner.NonCategoryFolders(root, exportFolder) is { Count: > 0 } plain)
            {
                items.Add(new ExportCheckItem(true,
                    L($"FiveM ne trouvera pas la ressource : « {string.Join("\\", plain)} » n'est pas un dossier de catégorie"),
                    [target],
                    L("Dans le dossier « resources », FiveM n'ouvre que les dossiers entre crochets (ex. [maps]) : renommez ")
                    + L($"le dossier en « [{plain[^1]}] », ou exportez directement dans « resources ».")));
            }
            // An earlier export of this project to another folder: one remark, not a conflict per file.
            var copies = ConflictScanner.FindOtherCopies(root, target, input.ResourceName);
            if (copies.Count > 0)
            {
                items.Add(new ExportCheckItem(true,
                    copies.Count == 1
                        ? L($"Une ancienne exportation de « {input.ResourceName} » se trouve dans un autre dossier")
                        : L($"{copies.Count} anciennes exportations de « {input.ResourceName} » se trouvent dans d'autres dossiers"),
                    copies,
                    L("Le dossier d'export a changé depuis la dernière exportation : le serveur aurait deux ressources du même nom. ")
                    + L("Supprimez l'ancienne copie, ou choisissez le même dossier d'export qu'avant.")));
            }
            ownFolders = [target, .. copies];
            var conflicts = Differing(ConflictScanner.ScanResources(root, ownFolders, fileNames));
            foreach (var group in conflicts.GroupBy(c => c.FileName, StringComparer.OrdinalIgnoreCase))
            {
                reported.Add(group.Key);
                items.Add(new ExportCheckItem(true,
                    L($"{group.Key} est aussi livré par {Owners(group, L("la ressource"), L("les ressources"))}"),
                    group.Select(c => c.Path).ToList(),
                    mapNames.Contains(group.Key)
                        ? L("FiveM ne charge qu'une version d'un même YMAP : les changements de l'une des deux ressources seront perdus ")
                          + L("(objets en double, suppression annulée...). Reprenez ses changements dans ce projet, puis retirez le ")
                          + L("fichier de l'autre ressource.")
                        : group.Key.EndsWith(".ynd", StringComparison.OrdinalIgnoreCase)
                            ? L("FiveM ne charge qu'une version d'un fichier de routes : les routes modifiées par l'une des deux ressources ")
                              + L("seront perdues. Reprenez ses changements dans ce projet, puis retirez le fichier de l'autre ressource.")
                            : L("FiveM ne charge qu'une version d'un fichier de même nom, et les deux sont différents : celui de l'une des ")
                              + L("deux ressources sera ignoré. Gardez-en un seul."),
                    group.ToList()));
            }
            scanned = conflicts.Count;
            summary = L($"Dossier analysé : {root}");
        }
        else
        {
            summary = L("Choisissez le dossier « resources » du serveur pour y chercher les conflits.");
        }

        foreach (var group in Differing(ConflictScanner.ScanProjects(input.OtherProjects, fileNames)).GroupBy(c => c.FileName, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(new ExportCheckItem(true,
                L($"{group.Key} est aussi modifié par {Owners(group, L("le projet"), L("les projets"))}"),
                group.Select(c => c.Path).ToList(),
                L("Si les deux projets sont installés sur le même serveur, un seul des deux fichiers sera chargé. ")
                + L("Reprenez ses changements dans ce projet, puis retirez le fichier de l'autre projet."), group.ToList()));
        }

        var duplicates = DuplicateGuids.Find(input.Maps.Select(m => (m.FileName, (IEnumerable<MapEntity>)m.Kept)));
        if (duplicates.Count > 0)
        {
            items.Add(new ExportCheckItem(false,
                L($"{duplicates.Count} identifiant(s) (guid) utilisé(s) par plusieurs objets"),
                duplicates.Take(MaxDetails).Select(d => L($"0x{d.Guid:X8} : {names.Describe(d.ArchetypeHash)} ({string.Join(", ", d.Files.GroupBy(f => f, StringComparer.OrdinalIgnoreCase).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key))})"))
                    .Concat(duplicates.Count > MaxDetails ? [L($"... et {duplicates.Count - MaxDetails} autre(s)")] : [])
                    .ToList(),
                L("Souvent des objets copiés à la main dans un autre éditeur. Le jeu l'accepte, mais un script ou un outil qui ")
                + L("cherche un objet par son guid peut tomber sur le mauvais. Le bouton ci-dessous donne un nouveau guid aux copies ")
                + L("(l'objet d'origine garde le sien, annulable avec Ctrl+Z)."),
                NewGuids: DuplicateGuids.Copies(input.Maps.Select(m => (!m.IsCustom, (IEnumerable<MapEntity>)m.Kept)))));
        }

        // Objects whose model the resource will not carry: one of another open project (exported on its own), or one found
        // nowhere (game, project, library) in the project's own maps.
        if (world.Maps is { } types)
        {
            var elsewhere = new List<MapEntity>();
            var unknown = new List<MapEntity>();
            foreach (var (_, _, isCustom, kept) in input.Maps)
            {
                foreach (var entity in kept)
                {
                    if (types.GetArchetype(entity.ArchetypeHash) is null)
                    {
                        if (isCustom)
                            unknown.Add(entity);
                    }
                    else if (types.GetArchetypeFile(entity.ArchetypeHash) is { } file && world.ProjectFiles?.ExtraStreamOf(file) is not null)
                        elsewhere.Add(entity);
                }
            }
            void AddModels(List<MapEntity> found, bool problem, string title, string advice)
            {
                if (found.Count == 0)
                    return;
                var groups = found.GroupBy(e => e.ArchetypeHash).OrderByDescending(g => g.Count()).Take(MaxDetails).ToList();
                items.Add(new ExportCheckItem(problem, title,
                    groups.Select(g => g.Count() > 1 ? $"{names.Describe(g.Key)} x{g.Count()}" : names.Describe(g.Key)).ToList(),
                    advice, Entities: groups.Select(g => g.First()).ToList()));
            }
            AddModels(elsewhere, true, L($"{elsewhere.Count} objet(s) utilisent un modèle d'un autre projet ouvert"),
                L("Ce modèle n'est pas copié dans cette ressource : sur le serveur, l'objet sera invisible sans la ressource de l'autre projet. ")
                + L("Installez les deux ressources, ou ajoutez les fichiers du modèle à ce projet (Projet > Ajouter des fichiers au projet)."));
            AddModels(unknown, false, L($"{unknown.Count} objet(s) des YMAP du projet utilisent un modèle introuvable"),
                L("Ni le jeu (avec la carte et le DLC choisis), ni le projet, ni la bibliothèque n'ont ce modèle : il doit venir d'une autre ")
                + L("ressource du serveur (pack de props), ou d'un DLC plus récent du jeu (sv_enforceGameBuild)."));
        }

        // Deleted scenery (now or in an earlier session): compared with the game's file.
        var scenery = new List<string>();
        var sceneryEntities = new List<(MapEntity, Archetype?)>();
        var removedEntities = new List<(MapEntity, Archetype?)>();
        var addedEntities = new List<MapEntity>();
        var uncertain = new List<string>();
        var uncertainEntities = new List<MapEntity>();
        int removedTotal = 0;
        int mapIndex = -1;
        var removedDoors = new List<string>();
        var movedDoors = new List<DoorCheck.MovedDoor>();
        if (world.Content is { } content)
        {
            var reader = new YmapReader();
            foreach (var (fileName, gamePath, isCustom, kept) in input.Maps)
            {
                mapIndex++;
                if (isCustom || gamePath is null)
                {
                    addedEntities.AddRange(kept);
                    continue;
                }
                if (content.ReadFile(gamePath) is not { } bytes)
                    continue;
                MapData original;
                try
                {
                    original = reader.Read(bytes);
                }
                catch (InvalidDataException)
                {
                    continue;
                }
                var (all, fromGameFile) = input.Sources is { } sources && mapIndex < sources.Count ? sources[mapIndex] : (kept, false);
                var compared = RemovedEntities.Compare(original.Entities, all, fromGameFile);
                var removed = compared.Removed;
                addedEntities.AddRange(compared.Added);
                foreach (var entity in compared.Uncertain)
                {
                    uncertain.Add($"{names.Describe(entity.ArchetypeHash)} ({fileName})");
                    uncertainEntities.Add(entity);
                }
                removedTotal += removed.Count;
                var doors = DoorCheck.Changed(original.Entities, kept, names.TryGet);
                removedDoors.AddRange(doors.Removed.Select(d => $"{names.Describe(d.ArchetypeHash)} ({fileName})"));
                movedDoors.AddRange(doors.Moved);
                foreach (var entity in removed)
                {
                    var archetype = world.Maps?.GetArchetype(entity.ArchetypeHash);
                    removedEntities.Add((entity, archetype));
                    if (!RemovedEntities.IsScenery(entity, archetype))
                        continue;
                    scenery.Add($"{names.Describe(entity.ArchetypeHash)} ({fileName})");
                    sceneryEntities.Add((entity, archetype));
                }
            }
        }
        if (uncertain.Count > 0)
        {
            items.Add(new ExportCheckItem(true,
                L($"{uncertain.Count} objet(s) du jeu impossibles à identifier avec certitude"),
                Limit(uncertain),
                L("Plusieurs objets du même modèle ont été supprimés, déplacés ou ajoutés près les uns des autres : NodeRunner ne sait pas ")
                + L("lequel est lequel, et ne retire donc pas leur collision ni leur occlusion. Vérifiez-les en jeu.")));
        }
        // Their collision, in the area's .ybn files: removed polygon by polygon (the files are shared with the neighbours).
        var cuts = new List<CollisionFileCut>();
        var collisionErrors = new List<string>();
        if (sceneryEntities.Count > 0 && world.Collisions is { } collisions)
            cuts = CollisionRemoval.Plan(collisions, sceneryEntities, collisionErrors, input.RemoveGround);
        if (cuts.Count > 0 && scanRoot is not null)
        {
            // A collision file covers a whole block: another resource changing anything in it ships the same file.
            var collisionConflicts = ConflictScanner.ScanResources(scanRoot, ownFolders,
                cuts.Select(c => c.FileName).Where(n => !reported.Contains(n)).ToList());
            foreach (var group in collisionConflicts.GroupBy(c => c.FileName, StringComparer.OrdinalIgnoreCase))
            {
                items.Add(new ExportCheckItem(true,
                    L($"{group.Key} (collision) est aussi livré par {Owners(group, L("la ressource"), L("les ressources"))}"),
                    group.Select(c => c.Path).ToList(),
                    L("FiveM ne charge qu'une version de ce fichier de collision : décochez-le plus bas, ou retirez-le de ")
                    + L("l'autre ressource.")));
            }
            scanned += collisionConflicts.Count;
        }
        // Their occluders, in the game's occluder map files (one mesh stands for a whole block): removed triangle by triangle.
        var occlusionCuts = new List<OccluderFileCut>();
        if (sceneryEntities.Count > 0)
            occlusionCuts = OcclusionRemoval.Plan(OccluderMaps.Get(world).Select(f => (f.GamePath, f.Current)), sceneryEntities);
        if (occlusionCuts.Count > 0 && scanRoot is not null)
        {
            var occlusionConflicts = ConflictScanner.ScanResources(scanRoot, ownFolders, occlusionCuts.Select(c => c.FileName).ToList());
            foreach (var group in occlusionConflicts.GroupBy(c => c.FileName, StringComparer.OrdinalIgnoreCase))
            {
                items.Add(new ExportCheckItem(true,
                    L($"{group.Key} (occlusion) est aussi livré par {Owners(group, L("la ressource"), L("les ressources"))}"),
                    group.Select(c => c.Path).ToList(),
                    L("FiveM ne charge qu'une version de ce fichier d'occlusion : décochez-le plus bas, ou retirez-le de ")
                    + L("l'autre ressource.")));
            }
            scanned += occlusionConflicts.Count;
        }
        if (occlusionCuts.Count > 0)
        {
            items.Add(new ExportCheckItem(false,
                L($"Occlusion retirée de {occlusionCuts.Count} fichier(s) (voir plus bas)"),
                Limit(occlusionCuts.Select(c => c.FileName).ToList()),
                L("Le jeu ne dessine pas ce qui est caché derrière un « occluder » : laissé à la place d'un bâtiment supprimé, ")
                + L("il ferait des trous dans le décor derrière lui. Ceux qui touchent ces bâtiments sont retirés.")));
        }
        if (scenery.Count > 0)
        {
            string objects = scenery.Count == 1 ? L("1 objet du décor supprimé") : L($"{scenery.Count} objets du décor supprimés");
            items.Add(cuts.Count > 0
                ? new ExportCheckItem(false,
                    L($"{objects} : collision retirée de {cuts.Count} fichier(s) .ybn (voir plus bas)"),
                    Limit(scenery),
                    L("Leur collision est dans les fichiers .ybn de la zone, partagés avec les voisins : seuls les morceaux ")
                    + L("situés dans la boîte de ces objets sont retirés, le sol est gardé. Vérifiez l'aperçu dans la vue 3D."))
                : new ExportCheckItem(true,
                    L($"{objects} : leur collision reste en jeu"),
                    Limit([.. scenery, .. collisionErrors]),
                    L("Aucun morceau de collision n'a été trouvé dans leur boîte (collisions non chargées ou fichiers illisibles) : ")
                    + L("un mur invisible peut rester à leur place.")));
        }
        if (input.StillSeenFromFar.Count > 0)
        {
            items.Add(new ExportCheckItem(false,
                input.StillSeenFromFar.Count == 1 ? L("1 objet supprimé reste visible de loin") : L($"{input.StillSeenFromFar.Count} objets supprimés restent visibles de loin"),
                Limit(input.StillSeenFromFar),
                L("Leur version simplifiée (LOD) représente aussi d'autres objets : elle est gardée.")));
        }

        CheckDoors(input, world, names, sceneryEntities.Select(s => s.Item1).ToList(), removedDoors, movedDoors, items);
        CheckDoorSwings(world, names, addedEntities.Concat(movedDoors.Select(m => m.Current)), cuts, items);
        CheckOccluders(world, names, items);
        CheckPathNodes(input, world, items);
        CheckPlacements(input, world, names, removedEntities, cuts, items);
        CheckNavMesh(world, names, addedEntities, sceneryEntities, cuts, items);
        CheckInteriors(input, world, names, items);
        CheckLodLinks(input, names, items);

        summary = L($"{input.Maps.Count} YMAP vérifiés ({removedTotal} objets retirés du jeu, {scanned} conflits). {summary}");
        return new Result(items, summary, cuts, occlusionCuts);
    }

    // Interiors placed by the shipped maps whose definition is broken (Properties > Interior health tells what).
    // Objects whose link to their simplified version (LOD) is broken: they vanish, or stay drawn, from far away.
    private static void CheckLodLinks(Input input, HashNames names, List<ExportCheckItem> items)
    {
        foreach (var group in (input.LodIssues ?? []).GroupBy(i => i.Kind).OrderBy(g => LodChainCheck.IsError(g.Key) ? 0 : 1))
        {
            var issues = group.ToList();
            int n = issues.Count;
            var (title, advice) = group.Key switch
            {
                LodChainCheck.Kind.ParentMapMissing => (L($"{n} objet(s) reliés à un LOD d'un YMAP parent absent"),
                    L("Le YMAP qui contient leur version simplifiée n'est ni dans le jeu ni dans le projet : de loin, rien ne les remplace. Ajoutez ce YMAP au projet.")),
                LodChainCheck.Kind.NoParentMap => (L($"{n} objet(s) gardent le lien vers un LOD d'un autre YMAP"),
                    L("Souvent des objets ou intérieurs recopiés d'un YMAP du jeu : leur YMAP n'a pas de YMAP parent, le jeu ignore ce lien. Sans effet visible.")),
                LodChainCheck.Kind.ParentMissing => (L($"{n} objet(s) reliés à un LOD qui n'existe pas"),
                    L("Le numéro de leur parent dépasse la liste des objets du YMAP (fichier modifié dans un autre outil ?). Le jeu peut afficher le mauvais objet de loin ou planter le chargement du YMAP.")),
                LodChainCheck.Kind.ParentNotCoarser => (L($"{n} objet(s) reliés à un « LOD » qui n'est pas plus simple qu'eux"),
                    L("Leur parent n'a pas un niveau de détail plus grossier (HD -> LOD -> SLOD) : le jeu ignore ce lien.")),
                LodChainCheck.Kind.OrphanWithParent => (L($"{n} objet(s) marqués « sans LOD » mais reliés à un LOD"),
                    L("Niveau « Orphan HD » avec un numéro de parent : le jeu ignore ce parent. Sans effet visible.")),
                _ => (L($"{n} objet(s) dont le LOD est supprimé"),
                    L("Leur version simplifiée est supprimée : ils restent visibles jusqu'à leur propre distance, puis plus rien ne les représente de loin.")),
            };
            string Describe(LodChainCheck.Issue i) =>
                $"{names.Describe(i.Entity.ArchetypeHash)} ({i.Entity.LodLevel}, {(i.Entity.Map?.FilePath is { } p ? Path.GetFileName(p) : "")})"
                + (i.Parent is { } parent ? L($" -> {names.Describe(parent.ArchetypeHash)} ({parent.LodLevel})") : "");
            items.Add(new ExportCheckItem(LodChainCheck.IsError(group.Key), title, Limit(issues.Select(Describe).ToList()), advice,
                Entities: issues.Take(MaxDetails).Select(i => i.Entity).ToList(),
                LodLinksToCut: LodChainCheck.CanCut(group.Key) ? issues.Select(i => i.Entity).ToList() : null));
        }
    }

    private static void CheckInteriors(Input input, WorldLoader world, HashNames names, List<ExportCheckItem> items)
    {
        if (world.Maps is not { } library)
            return;
        var broken = new List<(MapEntity Interior, int Errors)>();
        foreach (var interior in input.Maps.SelectMany(m => m.Kept).Where(e => e.IsInterior).DistinctBy(e => e.ArchetypeHash))
        {
            if (library.GetArchetype(interior.ArchetypeHash) is not { } archetype)
                continue;
            int errors = MloCheck.Check(archetype, hash => library.GetArchetype(hash) is not null).Count(i => MloCheck.IsError(i.Kind));
            if (errors > 0)
                broken.Add((interior, errors));
        }
        if (broken.Count == 0)
            return;
        items.Add(new ExportCheckItem(true,
            broken.Count == 1 ? L("1 intérieur (MLO) avec des erreurs") : L($"{broken.Count} intérieurs (MLO) avec des erreurs"),
            Limit(broken.Select(b => L($"{names.Describe(b.Interior.ArchetypeHash)} : {b.Errors} erreur(s)")).ToList()),
            L("Portails mal reliés ou mal formés, objets rattachés à aucune salle : une partie de l'intérieur peut disparaître en jeu. ")
            + L("Sélectionnez-le, puis Propriétés > Santé de l'intérieur pour le détail."),
            Entities: broken.Take(MaxDetails).Select(b => b.Interior).ToList()));
    }

    // Doors left where a building was deleted, doors at the same place, game doors moved or removed (door lock scripts
    // find doors by their position), door models of the project that will not open.
    private static void CheckDoors(Input input, WorldLoader world, HashNames names, List<MapEntity> deletedScenery,
        List<string> removedDoors, List<DoorCheck.MovedDoor> movedDoors, List<ExportCheckItem> items)
    {
        if (world.Maps is not { } library)
            return;
        string Describe(MapEntity e) => L($"{names.Describe(e.ArchetypeHash)} ({e.Position.X:0.00}, {e.Position.Y:0.00}, {e.Position.Z:0.00})");
        void Add(bool problem, string title, List<MapEntity> entities, string advice) =>
            items.Add(new ExportCheckItem(problem, title, Limit(entities.Select(Describe).ToList()), advice, Entities: entities.Take(MaxDetails).ToList()));

        var left = deletedScenery.Where(e => !Doors.IsDoor(names.TryGet(e.ArchetypeHash)))
            .SelectMany(e => Doors.Of(e, library, names.TryGet)).Distinct().ToList();
        if (left.Count > 0)
            Add(true, left.Count == 1 ? L("1 porte reste à la place d'un bâtiment supprimé") : L($"{left.Count} portes restent à la place d'un bâtiment supprimé"), left,
                L("Les portes sont des objets à part : elles flotteront dans le vide en jeu. Cliquez sur « Sélectionner » puis Suppr, ")
                + L("ou gardez-les si un autre bâtiment les utilise."));

        var kept = input.Maps.SelectMany(m => m.Kept)
            .Where(e => e.LodLevel is LodLevel.Hd or LodLevel.OrphanHd && Doors.IsDoor(names.TryGet(e.ArchetypeHash))).ToList();
        var pairs = DoorCheck.Duplicates(kept, library.EntitiesAround, names.TryGet);
        if (pairs.Count > 0)
            Add(true, pairs.Count == 1 ? L("2 portes au même endroit") : L($"{pairs.Count} paires de portes au même endroit"),
                pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToList(),
                L("Souvent une nouvelle porte posée sans supprimer celle du jeu : les deux se chevauchent et la porte semble ")
                + L("bloquée ou clignote. Supprimez celle qui est en trop."));

        if (movedDoors.Count > 0 || removedDoors.Count > 0)
        {
            var lines = movedDoors.Select(m => L($"{Describe(m.Current)} : déplacée de {System.Numerics.Vector3.Distance(m.Original.Position, m.Current.Position):0.00} m"))
                .Concat(removedDoors.Select(r => L($"{r} : supprimée"))).ToList();
            int count = lines.Count;
            items.Add(new ExportCheckItem(false,
                count == 1 ? L("1 porte du jeu déplacée ou supprimée") : L($"{count} portes du jeu déplacées ou supprimées"),
                Limit(lines),
                L("Les scripts de serrure (qb-doorlock, ox_doorlock...) trouvent une porte par son modèle et sa position exacte : ")
                + L("si votre serveur verrouille ces portes, mettez sa configuration à jour (sélectionnez-les, puis Propriétés > ... > ")
                + L("Copier pour doorlock)."),
                Entities: movedDoors.Take(MaxDetails).Select(m => m.Current).ToList()));
        }

        var frozen = kept.Where(e => library.GetArchetype(e.ArchetypeHash) is { } a && DoorCheck.IsFrozen(a, library.GetArchetypeFile(e.ArchetypeHash)))
            .GroupBy(e => e.ArchetypeHash).Select(g => g.First()).ToList();
        if (frozen.Count > 0)
            Add(false, frozen.Count == 1 ? L("1 modèle de porte du projet ne s'ouvrira pas") : L($"{frozen.Count} modèles de porte du projet ne s'ouvriront pas"), frozen,
                L($"Leur type (archétype, dans le .ytyp) n'a pas le drapeau « Dynamic » (0x{DoorCheck.DynamicFlag:X}) : le jeu les garde figées. ")
                + L($"Dans Sollumz, cochez « Dynamic » dans les drapeaux de l'archétype (les portes du jeu ont aussi 0x{DoorCheck.DoorFlag:X}), ")
                + L("puis réexportez le .ytyp. Ignorez ce message si la porte doit rester fermée."));
    }

    private const int MaxDoorSwingChecks = 300;

    // Swinging doors placed or moved by the project whose leaf runs into a wall or furniture when it opens.
    private static void CheckDoorSwings(WorldLoader world, HashNames names, IEnumerable<MapEntity> changed,
        List<CollisionFileCut> cuts, List<ExportCheckItem> items)
    {
        if (world.Collisions is null)
            return;
        var edits = new CollisionEdits();
        foreach (var cut in cuts)
            edits.SetRemoved(cut.File.Path, cut.Polygons, true);
        var query = new CollisionQuery();
        var blocked = new List<(MapEntity Door, string Line)>();
        foreach (var door in changed.Where(e => e.LodLevel is LodLevel.Hd or LodLevel.OrphanHd && Doors.IsDoor(names.TryGet(e.ArchetypeHash)))
                     .Distinct().Take(MaxDoorSwingChecks))
        {
            if (DoorAnimator.Check(door, world, query, edits) is not { NoPassage: true } c)
                continue;
            var sides = new List<string>();
            if (c.MinBlocked)
                sides.Add(L($"{MathF.Abs(c.ReachedMin):0}° au lieu de {MathF.Abs(c.WantedMin):0}°"));
            if (c.MaxBlocked)
                sides.Add(L($"{MathF.Abs(c.ReachedMax):0}° au lieu de {MathF.Abs(c.WantedMax):0}°"));
            var p = door.Position;
            blocked.Add((door, L($"{names.Describe(door.ArchetypeHash)} ({p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}) : {string.Join(L(" / "), sides)}")));
        }
        if (blocked.Count == 0)
            return;
        items.Add(new ExportCheckItem(false,
            blocked.Count == 1 ? L("1 porte ne s'ouvre pas assez pour passer") : L($"{blocked.Count} portes ne s'ouvrent pas assez pour passer"),
            Limit(blocked.Select(b => b.Line).ToList()),
            L("En jeu, la porte s'arrêtera sur le mur ou le meuble (collision). Souvent un pivot mal placé, une porte tournée du ")
            + L("mauvais côté ou un mur trop près. Sélectionnez-la et double-cliquez dessus pour la voir s'ouvrir ; ignorez ce ")
            + L("message si elle doit rester fermée ou est ouverte par un script."),
            Entities: blocked.Take(MaxDetails).Select(b => b.Door).ToList()));
    }

    // The road network files shipped with the export (areas changed by hand).
    private static void CheckPathNodes(Input input, WorldLoader world, List<ExportCheckItem> items)
    {
        if (world.PathNetwork is not { } network || input.PathAreas is not { Count: > 0 } areas)
            return;
        var issues = PathNodeCheck.Run(network, areas);
        static string Id(PathNodeId id) => $"{id.AreaId}:{id.NodeId}";
        foreach (var group in issues.GroupBy(i => i.Kind))
        {
            var list = group.ToList();
            int n = list.Count;
            var (title, advice) = group.Key switch
            {
                PathNodeCheck.Kind.Isolated => (n == 1 ? L("1 nœud de route sans aucun lien") : L($"{n} nœuds de route sans aucun lien"),
                    L("Aucune voiture n'y passera. Reliez-le (Propriétés > Relier à un autre nœud) ou supprimez-le.")),
                PathNodeCheck.Kind.MissingTarget => (n == 1 ? L("1 lien vers un nœud qui n'existe pas") : L($"{n} liens vers des nœuds qui n'existent pas"),
                    L("Le jeu peut planter en lisant ce .ynd. Supprimez ces liens (Propriétés > Liens, corbeille).")),
                PathNodeCheck.Kind.OneWay => (n == 1 ? L("1 lien sans lien retour") : L($"{n} liens sans lien retour"),
                    L("Le jeu attend chaque lien dans les deux nœuds. Supprimez le lien puis reliez à nouveau les deux nœuds.")),
                PathNodeCheck.Kind.NoLane => (n == 1 ? L("1 lien de route sans aucune voie") : L($"{n} liens de route sans aucune voie"),
                    L("0 voie aller et 0 retour : les voitures ne l'emprunteront pas. Réglez les voies dans Propriétés > Liens.")),
                _ => (n == 1 ? L("1 lien entre une route et un chemin piéton") : L($"{n} liens entre une route et un chemin piéton"),
                    L("Le jeu ne relie jamais une route à un chemin piéton : voitures ou piétons risquent de se perdre.")),
            };
            var lines = list.Select(i => i.Target is { } t ? L($"Nœud {Id(i.Node.Id)} -> {Id(t)}") : L($"Nœud {Id(i.Node.Id)}")).ToList();
            items.Add(new ExportCheckItem(group.Key != PathNodeCheck.Kind.MixedKinds, title, Limit(lines), advice,
                PathNodes: list.Take(MaxDetails).Select(i => i.Node).ToList()));
        }
    }

    // The boxes made or changed by hand, against the buildings, interiors, roads and the other boxes around them.
    private static void CheckOccluders(WorldLoader world, HashNames names, List<ExportCheckItem> items)
    {
        var checkedBoxes = new List<OccluderSelection>();
        var others = new List<OccluderSelection>();
        foreach (var file in OccluderMaps.Get(world))
        {
            for (int i = 0; i < file.Boxes.Count; i++)
            {
                if (!file.DeletedBoxes.Contains(i))
                    (file.IsProject || file.IsBoxChanged(i) ? checkedBoxes : others).Add(new OccluderSelection(file, OcclusionLayerPart.Boxes, i));
            }
        }
        if (checkedBoxes.Count == 0)
            return;
        var boxes = checkedBoxes.Select(s => s.Box!).ToList();

        var buildings = new List<PlacedVolume>();
        var interiors = new List<PlacedVolume>();
        if (world.Maps is { } library)
        {
            var seen = new HashSet<MapEntity>();
            foreach (var box in boxes)
            {
                float reach = new System.Numerics.Vector2(box.Size.X, box.Size.Y).Length() / 2 + 200f;
                foreach (var entity in library.EntitiesAround(new System.Numerics.Vector2(box.Center.X, box.Center.Y), reach))
                {
                    if (entity.Interior is not null || !seen.Add(entity)
                        || GroundSnap.LocalBox(library.GetArchetype(entity.ArchetypeHash)) is not var (min, max))
                        continue;
                    if (entity.IsInterior)
                        interiors.AddRange(OccluderCheck.Rooms(entity, library.GetArchetype(entity.ArchetypeHash)!, min, max));
                    else if (entity.LodLevel is LodLevel.Hd or LodLevel.OrphanHd && System.Numerics.Vector3.Distance(min, max) >= 3f)
                        buildings.Add(new PlacedVolume(entity.Transform, min, max));
                }
            }
        }

        var paths = new List<System.Numerics.Vector3>();
        if (world.PathNetwork is { } network)
        {
            var low = boxes.Select(b => b.Center - b.Size).Aggregate(System.Numerics.Vector3.Min);
            var high = boxes.Select(b => b.Center + b.Size).Aggregate(System.Numerics.Vector3.Max);
            foreach (var node in network.Areas.SelectMany(a => a.Nodes))
            {
                var p = node.Position;
                if (p.X >= low.X && p.X <= high.X && p.Y >= low.Y && p.Y <= high.Y && p.Z >= low.Z - 3f && p.Z <= high.Z)
                    paths.Add(p);
            }
        }

        var issues = OccluderCheck.Run(boxes, others.Select(s => s.Box!).ToList(), buildings, interiors, paths);
        string Name(OccluderSelection s) => L($"{s.File.FileName} : boîte {s.Index}");
        void Add(OccluderIssueKind kind, bool problem, string one, string several, string advice, Func<OccluderIssue, string> detail)
        {
            var found = issues.Where(i => i.Kind == kind).ToList();
            if (found.Count == 0)
                return;
            items.Add(new ExportCheckItem(problem, found.Count == 1 ? one : $"{found.Count} {several}",
                Limit(found.Select(detail).ToList()), advice, Occluders: found.Take(MaxDetails).Select(i => checkedBoxes[i.Box]).ToList()));
        }

        Add(OccluderIssueKind.InsideInterior, false, L("1 boîte d'occlusion empiète sur un intérieur (MLO)"), L("boîtes d'occlusion empiètent sur un intérieur (MLO)"),
            L("Le jeu ne dessine pas ce qui est derrière une boîte : vus de dehors (porte ouverte, fenêtres), les objets de ")
            + L("l'intérieur peuvent disparaître. Si l'intérieur se voit de dehors, réduisez la boîte pour qu'elle reste hors de ses pièces."),
            i => L($"{Name(checkedBoxes[i.Box])} (intérieur {names.Describe((uint)i.Other)})"));
        Add(OccluderIssueKind.OutsideBuildings, true, L("1 boîte d'occlusion dépasse des bâtiments"), L("boîtes d'occlusion dépassent des bâtiments"),
            L("Une partie de la boîte est dans le vide (rue, cour, ciel) : ce qui se trouve derrière disparaîtra en jeu alors qu'on ")
            + L("devrait le voir. Gardez la boîte à l'intérieur des murs, et vérifiez avec Calques > Occlusion > « Aperçu comme le jeu »."),
            i => Name(checkedBoxes[i.Box]));
        Add(OccluderIssueKind.AcrossPath, true, L("1 boîte d'occlusion sur une route ou un trottoir"), L("boîtes d'occlusion sur une route ou un trottoir"),
            L("Des véhicules ou des piétons du jeu passent dans la boîte : elle est sûrement à côté du bâtiment au lieu d'être dedans."),
            i => Name(checkedBoxes[i.Box]));
        Add(OccluderIssueKind.TooSmall, false, L("1 boîte d'occlusion trop petite"), L("boîtes d'occlusion trop petites"),
            L("Moins de 4 m² sur sa plus grande face : elle ne cache presque rien. Agrandissez-la ou supprimez-la."),
            i => Name(checkedBoxes[i.Box]));
        Add(OccluderIssueKind.Duplicate, false, L("1 boîte d'occlusion en double"), L("boîtes d'occlusion en double"),
            L("Elle est presque entièrement dans une autre boîte : elle ne cache rien de plus. Supprimez-la."),
            i => L($"{Name(checkedBoxes[i.Box])} (dans {Name(i.Other >= 0 ? checkedBoxes[(int)i.Other] : others[(int)(-1 - i.Other)])})"));
    }

    // Byte for byte; an unreadable file counts as different.
    private static bool SameContent(string a, string b)
    {
        try
        {
            var first = new FileInfo(a);
            var second = new FileInfo(b);
            if (first.Length != second.Length)
                return false;
            return System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a))
                .AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(b)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Owners(IEnumerable<MapConflict> conflicts, string one, string several)
    {
        var owners = conflicts.Select(c => $"« {c.Owner} »").Distinct().ToList();
        return $"{(owners.Count == 1 ? one : several)} {string.Join(", ", owners)}";
    }

    private static List<string> Limit(List<string> lines) =>
        lines.Count <= MaxDetails ? lines : [.. lines.Take(MaxDetails), L($"... et {lines.Count - MaxDetails} autres")];
}
