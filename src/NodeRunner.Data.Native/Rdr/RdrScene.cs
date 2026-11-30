using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Textures;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// The map of Red Dead Redemption in the form the 3D view draws (the GTA V one): each sector file (".wsi") of a place
// ("game\redemption\territory_swall\<place>.rpf") becomes a map of the objects it places, each model an archetype found
// in the place's ".wvd" files, textured by the sector's shared dictionary (the ".wvd" beside it), then by the pool of
// shared textures (TexturePool). The ground is made of the pieces of terrainlodres.rpf, already where they stand: level
// 1 (colours flattened by the game) wherever it exists, replaced up close by level 0 (its layers blended), levels 2 and
// 3 around it. The plants of the vegetation files
// (treeres.rpf) make one map per file. Left out like GTA V's online map: the multiplayer places and objects ("dlc*"
// archives, "mp_*" names), and the second state of the places that have two ("*after", kept: "*before").
public sealed class RdrScene
{
    public required MapLibrary Library { get; init; }

    public required ModelCatalog Models { get; init; }

    public required TextureCatalog Textures { get; init; }

    public required HashNames Names { get; init; }

    // Texture of the shared pool -> its dictionary.
    public required IReadOnlyDictionary<uint, string> TexturePool { get; init; }

    // Models already modelled where they stand (buildings, the ground), moved by the model reader so that they sit around
    // their own middle, as the 3D view needs to measure their distance (file -> model hash -> the middle taken away).
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<uint, Vector3>> Recentered { get; init; }

    // Placed objects whose model was found in no place file.
    public int MissingModels { get; private init; }

    // The places' lamps.
    public IReadOnlyList<RdrLight> Lights { get; private init; } = [];

    private const string PlacesFolder = @"game\redemption\territory_swall\";

    // Small objects disappear sooner than buildings, as in the game.
    private const float LodPerRadius = 40f, MinLodDistance = 80f, MaxLodDistance = 2000f;

    // Stand-ins of the places, seen from afar; how far around its box a stand-in takes the buildings it stands for.
    private const float StandInLodDistance = 6000f, StandInMargin = 30f;

    // MapEntity.Flags: the parent is in the map's parent map.
    private const uint LodInParentMap = 8;

    // A town seen from afar: "*_ultralowlod*", or a model named after its place ("armadillo01x" in "armadillo.rpf",
    // Armadillo having no "ultralowlod").
    private static bool IsStandIn(string modelPath)
    {
        string name = Path.GetFileNameWithoutExtension(modelPath);
        if (name.Contains("ultralowlod", StringComparison.OrdinalIgnoreCase))
            return true;
        int archive = modelPath.IndexOf(".rpf", StringComparison.OrdinalIgnoreCase);
        string place = archive < 0 ? "" : Path.GetFileName(modelPath[..archive]);
        return place.Length > 0 && name.Length > place.Length + 1 && name.StartsWith(place, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith('x') && name.AsSpan(place.Length, name.Length - place.Length - 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static float LodDistanceOf(RdrModelEntry model) =>
        Math.Clamp((model.BoundsMax - model.BoundsMin).Length() * 0.5f * LodPerRadius, MinLodDistance, MaxLodDistance);

    // The ground stays in view far away; the outer levels (mountains, sea around the map) even further.
    private const float GroundLodDistance = 4000f, OuterGroundLodDistance = 9000f;

    // Grass is only drawn near (the game stops it at a few tens of metres).
    private const float GrassLodDistance = 100f;

    // The detailed ground (level 0) takes over from level 1 within this distance.
    private const float DetailedGroundDistance = 400f;

    // Grid of the ground already covered by a finer level.
    private const float CoverCell = 64f;

    public static bool IsPlaceArchive(string archive)
    {
        if (!archive.StartsWith(PlacesFolder, StringComparison.OrdinalIgnoreCase)
            || !archive.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            return false;
        string name = Path.GetFileNameWithoutExtension(archive);
        return !name.StartsWith("dlc", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("after", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMultiplayer(string name) => name.StartsWith("mp_", StringComparison.OrdinalIgnoreCase);

    // Plants smaller than this are most of the plants (desert bushes): left out when memory is short.
    public const float SmallPlantRadius = 1.5f;

    // smallPlants: false leaves out the plants smaller than SmallPlantRadius (about two thirds of a million objects).
    public static RdrScene Build(RdrFileSystem files, RdrIndex index, bool smallPlants = true)
    {
        var archetypes = new Dictionary<uint, Archetype>();
        var offsets = new Dictionary<uint, Vector3>();
        var modelFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dictionaries = new Dictionary<uint, string>();
        var fragments = new Dictionary<uint, string>();
        var lights = new List<RdrLight>();
        var sharedTextures = new Dictionary<uint, string>();
        var names = new HashNames();
        var maps = new List<(MapData, string)>();
        var recentered = new Dictionary<string, Dictionary<uint, Vector3>>(StringComparer.OrdinalIgnoreCase);
        int missing = 0;

        var modelsByArchive = index.Models
            .GroupBy(m => ArchiveOf(m.Value.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Key).ToList(), StringComparer.OrdinalIgnoreCase);
        var sectorsByArchive = files.EnumerateFiles(".wsi")
            .GroupBy(ArchiveOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Order(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (string archive in files.EnumerateArchives().Where(IsPlaceArchive).Order(StringComparer.OrdinalIgnoreCase))
        {
            string place = Path.GetFileNameWithoutExtension(archive).ToLowerInvariant();
            // Each sector file of the place (a town has one, the wilderness one per square) is a map; the models no
            // record places, already where they stand (a town's ground), join the map named after the place.
            var sectors = new List<(string Name, string Path, uint Textures, List<RdrPlacement> Placements)>();
            var placed = new HashSet<uint>();
            foreach (string sectorPath in sectorsByArchive.GetValueOrDefault(archive) ?? [])
            {
                string name = Path.GetFileNameWithoutExtension(sectorPath).ToLowerInvariant();
                var (placements, sectorLights) = ReadSector(files, sectorPath);
                lights.AddRange(sectorLights);
                placed.UnionWith(placements.Select(p => p.ModelHash));
                sectors.Add((name, sectorPath, SharedTextures(files, Path.ChangeExtension(sectorPath, ".wvd"), name, sharedTextures), placements));
            }
            var unplaced = (modelsByArchive.GetValueOrDefault(archive) ?? []).Where(h => !placed.Contains(h)).ToList();
            if (unplaced.Count > 0)
            {
                int own = sectors.FindIndex(s => s.Name == place);
                if (own < 0)
                {
                    string folder = Path.Combine(archive, place, place);
                    sectors.Add((place, folder, SharedTextures(files, Path.Combine(folder, place + ".wvd"), place, sharedTextures), []));
                    own = sectors.Count - 1;
                }
                sectors[own].Placements.AddRange(unplaced.Select(h => new RdrPlacement(h, "", Matrix4x4.Identity, Vector3.Zero, 0f)));
            }

            // A place's stand-ins seen from afar ("*_ultralowlod*": a part of the town in a few boxes) are the parents of
            // the buildings they stand for (those modelled where they stand, whose middle lies in the stand-in's box):
            // drawn while their buildings load, as the lower-detail models of GTA V. They make a map of their own.
            var standIns = new List<(RdrPlacement Placement, RdrModelEntry Model, uint Textures)>();
            foreach (var sector in sectors)
            {
                foreach (var placement in sector.Placements)
                {
                    if (index.Models.TryGetValue(placement.ModelHash, out var model) && IsStandIn(model.Path)
                        && !IsMultiplayer(Path.GetFileName(model.Path)))
                        standIns.Add((placement, model, sector.Textures));
                }
            }
            var parentOf = new Dictionary<(int Sector, int Placement), int>();
            var childLod = new float[standIns.Count];
            var childCount = new int[standIns.Count];
            for (int s = 0; s < sectors.Count && standIns.Count > 0; s++)
            {
                for (int i = 0; i < sectors[s].Placements.Count; i++)
                {
                    var placement = sectors[s].Placements[i];
                    if (!placement.Transform.IsIdentity || IsMultiplayer(placement.Name) || placement.Variant
                        || !index.Models.TryGetValue(placement.ModelHash, out var model) || IsStandIn(model.Path)
                        || IsMultiplayer(Path.GetFileName(model.Path)))
                        continue;
                    var middle = (model.BoundsMin + model.BoundsMax) * 0.5f;
                    int best = -1;
                    float bestArea = float.MaxValue;
                    for (int k = 0; k < standIns.Count; k++)
                    {
                        var (min, max) = (standIns[k].Model.BoundsMin, standIns[k].Model.BoundsMax);
                        float area = (max.X - min.X) * (max.Y - min.Y);
                        if (middle.X >= min.X - StandInMargin && middle.X <= max.X + StandInMargin
                            && middle.Y >= min.Y - StandInMargin && middle.Y <= max.Y + StandInMargin && area < bestArea)
                            (best, bestArea) = (k, area);
                    }
                    if (best < 0)
                        continue;
                    parentOf[(s, i)] = best;
                    childLod[best] = Math.Max(childLod[best], LodDistanceOf(model));
                    childCount[best]++;
                }
            }
            // A stand-in standing for no building shows only beyond the distance at which the place's objects all
            // disappear.
            float farthest = sectors.SelectMany(s => s.Placements)
                .Select(p => index.Models.TryGetValue(p.ModelHash, out var m) && !IsStandIn(m.Path) ? LodDistanceOf(m) : 0f)
                .DefaultIfEmpty(0f).Max();
            string standInMap = place + "_lod";
            if (standIns.Count > 0)
            {
                var entities = new List<MapEntity>();
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                for (int k = 0; k < standIns.Count; k++)
                {
                    var (entity, boxMin, boxMax) = Place(standIns[k].Placement, standIns[k].Model, standIns[k].Textures);
                    entities.Add(new MapEntity
                    {
                        ArchetypeHash = entity.ArchetypeHash,
                        Position = entity.Position,
                        StoredRotation = entity.StoredRotation,
                        LodLevel = LodLevel.Lod,
                        LodDistance = StandInLodDistance,
                        ChildLodDistance = childCount[k] > 0 ? childLod[k] : farthest,
                        ChildCount = childCount[k],
                    });
                    min = Vector3.Min(min, boxMin);
                    max = Vector3.Max(max, boxMax);
                }
                names.Add(standInMap);
                maps.Add((new MapData
                {
                    NameHash = Joaat.Hash(standInMap),
                    Entities = entities,
                    EntitiesExtentsMin = min,
                    EntitiesExtentsMax = max,
                    StreamingExtentsMin = min,
                    StreamingExtentsMax = max,
                }, Path.Combine(archive, place)));
            }

            for (int s = 0; s < sectors.Count; s++)
            {
                var (name, path, textureDictionary, placements) = sectors[s];
                var entities = new List<MapEntity>();
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                for (int i = 0; i < placements.Count; i++)
                {
                    var placement = placements[i];
                    // Another state of a building only shows when the story swaps it in.
                    if (IsMultiplayer(placement.Name) || placement.Variant)
                        continue;
                    if (!(placement.Prop ? index.Fragments : index.Models).TryGetValue(placement.ModelHash, out var model))
                    {
                        missing++;
                        continue;
                    }
                    if (IsMultiplayer(Path.GetFileName(model.Path)) || IsStandIn(model.Path))
                        continue;
                    var (entity, boxMin, boxMax) = Place(placement, model, textureDictionary);
                    if (parentOf.TryGetValue((s, i), out int parent))
                    {
                        entity = new MapEntity
                        {
                            ArchetypeHash = entity.ArchetypeHash,
                            Position = entity.Position,
                            StoredRotation = entity.StoredRotation,
                            LodLevel = LodLevel.Hd,
                            LodDistance = entity.LodDistance,
                            ParentIndex = parent,
                            Flags = LodInParentMap,
                        };
                    }
                    entities.Add(entity);
                    min = Vector3.Min(min, boxMin);
                    max = Vector3.Max(max, boxMax);
                }
                if (entities.Count == 0)
                    continue;
                names.Add(name);
                maps.Add((new MapData
                {
                    NameHash = Joaat.Hash(name),
                    ParentHash = entities.Any(e => e.ParentIndex >= 0) ? Joaat.Hash(standInMap) : 0,
                    Entities = entities,
                    EntitiesExtentsMin = min,
                    EntitiesExtentsMax = max,
                    StreamingExtentsMin = min,
                    StreamingExtentsMax = max,
                }, path));
            }
        }

        // An object of a place as the 3D view draws it (an orphan detailed object), with its box in the world.
        (MapEntity Entity, Vector3 Min, Vector3 Max) Place(RdrPlacement placement, RdrModelEntry model, uint textureDictionary)
        {
            if (placement.Name.Length > 0)
                names.Add(placement.Name);
            if (placement.Prop && !archetypes.ContainsKey(placement.ModelHash))
            {
                archetypes[placement.ModelHash] = ToArchetype(placement.ModelHash, model, 0, fragment: true);
                fragments[placement.ModelHash] = model.Path;
                offsets[placement.ModelHash] = Vector3.Zero;
            }
            else if (!placement.Prop)
            {
                modelFiles.Add(model.Path);
                dictionaries[DictionaryHash(model.Path)] = model.Path;
            }
            if (!archetypes.TryGetValue(placement.ModelHash, out var archetype))
            {
                // Placed where it was modelled: moved around its middle (no model is both placed so and moved).
                var middle = placement.Transform.IsIdentity ? (model.BoundsMin + model.BoundsMax) * 0.5f : Vector3.Zero;
                if (middle != Vector3.Zero)
                    Recenter(recentered, model.Path, placement.ModelHash, middle);
                archetypes[placement.ModelHash] = archetype = ToArchetype(placement.ModelHash,
                    model with { BoundsMin = model.BoundsMin - middle, BoundsMax = model.BoundsMax - middle }, textureDictionary);
                offsets[placement.ModelHash] = middle;
            }
            var transform = Matrix4x4.CreateTranslation(offsets[placement.ModelHash]) * placement.Transform;
            var entity = new MapEntity
            {
                ArchetypeHash = placement.ModelHash,
                Position = transform.Translation,
                // Stored inverted, as in the GTA V maps.
                StoredRotation = Quaternion.Conjugate(Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(placement.Transform))),
                LodLevel = LodLevel.OrphanHd,
                LodDistance = archetype.LodDistance,
            };
            var (boxMin, boxMax) = WorldBox(archetype, transform);
            return (entity, boxMin, boxMax);
        }

        AddGround(index, archetypes, dictionaries, names, maps, recentered);
        AddPlants(files, index, archetypes, fragments, names, maps, smallPlants);
        if (smallPlants)
            AddGrass(files, archetypes, dictionaries, names, maps);
        foreach (string path in modelFiles)
            names.Add(Path.GetFileNameWithoutExtension(path));
        return new RdrScene
        {
            Library = MapLibrary.FromMaps(archetypes.Values, maps),
            Models = ModelCatalog.FromIndex(new Dictionary<uint, string>(), dictionaries, fragments),
            Textures = new TextureCatalog(sharedTextures, new Dictionary<uint, uint>()),
            Names = names,
            TexturePool = index.Textures,
            Recentered = recentered.ToDictionary(r => r.Key, r => (IReadOnlyDictionary<uint, Vector3>)r.Value, StringComparer.OrdinalIgnoreCase),
            MissingModels = missing,
            Lights = lights,
        };
    }

    // One map per ground file; a piece of an outer level only where no finer level lies. A piece of level 1 (128 m) is
    // the parent of the pieces of level 0 (64 m, in other files) whose middle lies on it, drawn instead of it up close.
    private static void AddGround(RdrIndex index, Dictionary<uint, Archetype> archetypes, Dictionary<uint, string> dictionaries,
        HashNames names, List<(MapData, string)> maps, Dictionary<string, Dictionary<uint, Vector3>> recentered)
    {
        var detailed = index.Terrain.Where(t => t.Level == 0)
            .ToLookup(t => DetailCell((t.BoundsMin + t.BoundsMax) * 0.5f));
        // Each piece is named after its file and its number in it ("ground0_tile_136_-28_2").
        var numbers = new Dictionary<(string, uint), int>();
        foreach (var file in index.Terrain.GroupBy(t => t.Path.ToLowerInvariant()))
        {
            int number = 0;
            foreach (var piece in file)
                numbers.TryAdd((file.Key, piece.Hash), number++);
        }
        var covered = new HashSet<(int, int)>();
        foreach (var level in index.Terrain.Where(t => t.Level > 0).GroupBy(t => t.Level).OrderBy(g => g.Key))
        {
            var kept = level.Where(t => !covered.Contains(Cell((t.BoundsMin + t.BoundsMax) * 0.5f))).ToList();
            foreach (var piece in kept)
                Cover(covered, piece.BoundsMin, piece.BoundsMax);
            foreach (var file in kept.GroupBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
            {
                string name = $"ground{level.Key}_{Path.GetFileNameWithoutExtension(file.Key).ToLowerInvariant()}";
                var entities = new List<MapEntity>();
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                float lod = level.Key == 1 ? GroundLodDistance : OuterGroundLodDistance;
                foreach (var piece in file)
                {
                    var finer = level.Key == 1 ? detailed[DetailCell((piece.BoundsMin + piece.BoundsMax) * 0.5f)].Where(c => Holds(piece, c)).ToList() : [];
                    AddPiece(piece, name, lod, finer.Count == 0 ? LodLevel.OrphanHd : LodLevel.Lod, -1, finer.Count);
                    int parent = entities.Count - 1;
                    foreach (var child in finer)
                        AddPiece(child, $"ground0_{Path.GetFileNameWithoutExtension(child.Path).ToLowerInvariant()}", DetailedGroundDistance,
                            LodLevel.Hd, parent, 0);
                }
                names.Add(name);
                maps.Add((new MapData
                {
                    NameHash = Joaat.Hash(name),
                    Entities = entities,
                    EntitiesExtentsMin = min,
                    EntitiesExtentsMax = max,
                    StreamingExtentsMin = min,
                    StreamingExtentsMax = max,
                }, file.Key));

                void AddPiece(RdrTerrainEntry piece, string prefix, float distance, LodLevel lodLevel, int parentIndex, int children)
                {
                    uint dictionary = DictionaryHash(piece.Path);
                    dictionaries[dictionary] = piece.Path;
                    string pieceName = $"{prefix}_{numbers[(piece.Path.ToLowerInvariant(), piece.Hash)]}";
                    names.Add(pieceName);
                    uint archetypeHash = Joaat.Hash(pieceName);
                    var center = (piece.BoundsMin + piece.BoundsMax) * 0.5f;
                    Recenter(recentered, piece.Path, piece.Hash, center);
                    archetypes[archetypeHash] = new Archetype
                    {
                        NameHash = archetypeHash,
                        Kind = ArchetypeKind.Base,
                        BoundsMin = piece.BoundsMin - center,
                        BoundsMax = piece.BoundsMax - center,
                        SphereCenter = Vector3.Zero,
                        SphereRadius = (piece.BoundsMax - piece.BoundsMin).Length() * 0.5f,
                        LodDistance = distance,
                        AssetType = ArchetypeAssetType.DrawableDictionary,
                        DrawableDictionaryHash = dictionary,
                        AssetNameHash = piece.Hash,
                    };
                    var entity = new MapEntity
                    {
                        ArchetypeHash = archetypeHash,
                        Position = center,
                        StoredRotation = Quaternion.Identity,
                        LodLevel = lodLevel,
                        LodDistance = distance,
                        ParentIndex = parentIndex,
                        ChildLodDistance = lodLevel == LodLevel.Lod ? DetailedGroundDistance : 0f,
                        ChildCount = children,
                    };
                    entities.Add(entity);
                    min = Vector3.Min(min, piece.BoundsMin);
                    max = Vector3.Max(max, piece.BoundsMax);
                }
            }
        }
    }

    private static void AddPlants(RdrFileSystem files, RdrIndex index, Dictionary<uint, Archetype> archetypes,
        Dictionary<uint, string> fragments, HashNames names, List<(MapData, string)> maps, bool smallPlants)
    {
        foreach (string path in files.AllFiles.Where(RdrIndex.IsVegetationFile).Order(StringComparer.OrdinalIgnoreCase))
        {
            List<RdrTree> plants;
            try
            {
                plants = files.ReadResource(path) is { } resource ? RdrTrees.Read(new Resource(resource.Data, resource.SystemSize)) : [];
            }
            catch (InvalidDataException)
            {
                continue;
            }
            var entities = new List<MapEntity>(plants.Count);
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var plant in plants)
            {
                uint hash = Joaat.Hash(plant.Model);
                if (!index.Fragments.TryGetValue(hash, out var model)
                    || !smallPlants && (model.BoundsMax - model.BoundsMin).Length() * 0.5f < SmallPlantRadius)
                    continue;
                if (!archetypes.TryGetValue(hash, out var archetype))
                {
                    archetypes[hash] = archetype = ToArchetype(hash, model, 0, fragment: true);
                    fragments[hash] = model.Path;
                    names.Add(plant.Model);
                }
                var turn = RdrTrees.TurnAt(plant.Position);
                entities.Add(new MapEntity
                {
                    ArchetypeHash = hash,
                    Position = plant.Position,
                    StoredRotation = Quaternion.Conjugate(turn),
                    LodLevel = LodLevel.OrphanHd,
                    LodDistance = archetype.LodDistance,
                });
                var (boxMin, boxMax) = WorldBox(archetype, Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(plant.Position));
                min = Vector3.Min(min, boxMin);
                max = Vector3.Max(max, boxMax);
            }
            if (entities.Count == 0)
                continue;
            string name = "plants_" + Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            names.Add(name);
            maps.Add((new MapData
            {
                NameHash = Joaat.Hash(name),
                Entities = entities,
                EntitiesExtentsMin = min,
                EntitiesExtentsMax = max,
                StreamingExtentsMin = min,
                StreamingExtentsMax = max,
            }, path));
        }
    }

    // Each square of grass is one object, its model built from the grass file (RdrGrass) and textured from the grass
    // textures of the shared pool.
    private static void AddGrass(RdrFileSystem files, Dictionary<uint, Archetype> archetypes, Dictionary<uint, string> dictionaries,
        HashNames names, List<(MapData, string)> maps)
    {
        var paths = files.AllFiles.Where(RdrGrass.IsGrassFile).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var patchesOf = new List<RdrGrassPatch>?[paths.Count];
        Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, i =>
        {
            try
            {
                patchesOf[i] = files.ReadResource(paths[i]) is { } resource ? RdrGrass.Read(new Resource(resource.Data, resource.SystemSize)) : null;
            }
            catch (InvalidDataException)
            {
                // A damaged file only leaves its grass out.
            }
        });
        for (int f = 0; f < paths.Count; f++)
        {
            if (patchesOf[f] is not { } patches)
                continue;
            string path = paths[f];
            var entities = new List<MapEntity>(patches.Count);
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (int i = 0; i < patches.Count; i++)
            {
                if (patches[i].Tufts == 0)
                    continue;
                var (middle, boxMin, boxMax) = RdrGrass.Bounds(patches[i]);
                uint hash = RdrGrass.ModelHash(path, i);
                names.Add(RdrGrass.ModelName(path, i));
                var archetype = ToArchetype(hash, new RdrModelEntry(path, boxMin, boxMax), 0, lodDistance: GrassLodDistance);
                archetypes[hash] = archetype;
                entities.Add(new MapEntity
                {
                    ArchetypeHash = hash,
                    Position = middle,
                    StoredRotation = Quaternion.Identity,
                    LodLevel = LodLevel.OrphanHd,
                    LodDistance = GrassLodDistance,
                });
                min = Vector3.Min(min, middle + boxMin);
                max = Vector3.Max(max, middle + boxMax);
            }
            if (entities.Count == 0)
                continue;
            dictionaries[DictionaryHash(path)] = path;
            string name = "grass_" + Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            names.Add(name);
            maps.Add((new MapData
            {
                NameHash = Joaat.Hash(name),
                Entities = entities,
                EntitiesExtentsMin = min,
                EntitiesExtentsMax = max,
                StreamingExtentsMin = min,
                StreamingExtentsMax = max,
            }, path));
        }
    }

    private static void Recenter(Dictionary<string, Dictionary<uint, Vector3>> recentered, string path, uint model, Vector3 middle)
    {
        if (!recentered.TryGetValue(path, out var models))
            recentered[path] = models = [];
        models[model] = middle;
    }

    private static (int, int) DetailCell(Vector3 point) => ((int)MathF.Floor(point.X / 128f), (int)MathF.Floor(point.Y / 128f));

    private static bool Holds(RdrTerrainEntry piece, RdrTerrainEntry finer)
    {
        var middle = (finer.BoundsMin + finer.BoundsMax) * 0.5f;
        return middle.X >= piece.BoundsMin.X && middle.X < piece.BoundsMax.X && middle.Y >= piece.BoundsMin.Y && middle.Y < piece.BoundsMax.Y;
    }

    private static (int, int) Cell(Vector3 point) => ((int)MathF.Floor(point.X / CoverCell), (int)MathF.Floor(point.Y / CoverCell));

    private static void Cover(HashSet<(int, int)> covered, Vector3 min, Vector3 max)
    {
        var (x0, y0) = Cell(min);
        var (x1, y1) = Cell(max);
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                covered.Add((x, y));
    }

    // Files are found by their whole path: names repeat across folders (the ground's levels, multiplayer copies).
    private static uint DictionaryHash(string path) => Joaat.Hash(path.ToLowerInvariant());

    private static (List<RdrPlacement>, List<RdrLight>) ReadSector(RdrFileSystem files, string path)
    {
        try
        {
            if (files.ReadResource(path) is not { } sector)
                return ([], []);
            var res = new Resource(sector.Data, sector.SystemSize);
            return (RdrSector.Read(res), RdrSector.ReadLights(res));
        }
        catch (InvalidDataException)
        {
            return ([], []);
        }
    }

    // The ".wvd" beside a sector holds the textures its models share: their texture dictionary (0 if none).
    private static uint SharedTextures(RdrFileSystem files, string path, string name, Dictionary<uint, string> dictionaries)
    {
        if (!files.FileExists(path))
            return 0;
        uint hash = Joaat.Hash(name);
        dictionaries[hash] = path;
        return hash;
    }

    // "game\redemption\territory_swall\armadillo.rpf\..." -> "game\redemption\territory_swall\armadillo.rpf".
    private static string ArchiveOf(string path)
    {
        int end = path.IndexOf(".rpf" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? path : path[..(end + 4)];
    }

    private static Archetype ToArchetype(uint hash, RdrModelEntry model, uint textureDictionary, bool fragment = false,
        float? lodDistance = null)
    {
        var center = (model.BoundsMin + model.BoundsMax) * 0.5f;
        float radius = (model.BoundsMax - model.BoundsMin).Length() * 0.5f;
        return new Archetype
        {
            NameHash = hash,
            Kind = ArchetypeKind.Base,
            BoundsMin = model.BoundsMin,
            BoundsMax = model.BoundsMax,
            SphereCenter = center,
            SphereRadius = radius,
            LodDistance = lodDistance ?? LodDistanceOf(model),
            TextureDictionaryHash = textureDictionary,
            AssetType = fragment ? ArchetypeAssetType.Fragment : ArchetypeAssetType.DrawableDictionary,
            DrawableDictionaryHash = fragment ? 0 : DictionaryHash(model.Path),
            AssetNameHash = hash,
        };
    }

    // The archetype's box moved to where the object stands (a box around the turned box).
    private static (Vector3 Min, Vector3 Max) WorldBox(Archetype archetype, Matrix4x4 transform)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int corner = 0; corner < 8; corner++)
        {
            var p = new Vector3(
                (corner & 1) == 0 ? archetype.BoundsMin.X : archetype.BoundsMax.X,
                (corner & 2) == 0 ? archetype.BoundsMin.Y : archetype.BoundsMax.Y,
                (corner & 4) == 0 ? archetype.BoundsMin.Z : archetype.BoundsMax.Z);
            var world = Vector3.Transform(p, transform);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
        return (min, max);
    }
}
