using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Native.Manhunt2;

// One Manhunt 2 level in the form the 3D view draws: its scenery sectors where they stand, and the objects of
// entity_pc.inst with the models their records name (from the level's .mdl, else from the global ones).
public sealed class Mh2Level
{
    // Objects not drawn yet: characters (their body and head are put together by the game) and the light halos
    // (ADDITIVEBLEND, drawn by adding light).
    private static readonly HashSet<string> CharacterClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "EC_HUNTER", "EC_PEDHEAD", "EC_PLAYER", "EC_PED",
    };

    // Helpers the game never draws: particle effect points, invisible blockers, trigger boxes.
    private static readonly HashSet<string> HelperModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "PFX", "BoxBlocker", "collisionbox", "triangle",
    };

    private const float DrawDistance = 400f;

    public required string Name { get; init; }

    public required MapLibrary Library { get; init; }

    public required ModelCatalog Models { get; init; }

    public required TextureCatalog Textures { get; init; }

    public required HashNames Names { get; init; }

    public required Vector3 BoundsMin { get; init; }

    public required Vector3 BoundsMax { get; init; }

    // Where the player starts the level (camera placed there when the level opens), null when the file has none.
    public (Vector3 Position, Quaternion Rotation)? PlayerStart { get; init; }

    public int SectorCount { get; init; }

    public int ObjectCount { get; init; }

    // Placed objects whose model is in none of the files.
    public int MissingModels { get; init; }

    public List<string> Errors { get; } = [];

    // What the files say of each placed object: its entry in entity_pc.inst and the record (.glg) it uses.
    public required IReadOnlyDictionary<MapEntity, (Mh2Placement Placement, Mh2Record Record)> Placements { get; init; }

    // Every model the level can use (its own .mdl, then the global ones), for the model viewer.
    public required IReadOnlyList<Mh2ModelEntry> AllModels { get; init; }

    // A level folder as it reads: "A01_Escape_Asylum" -> ("01", "Escape Asylum"), "A07_2Tolerance_Zone" ->
    // ("07", "Tolerance Zone 2"), "A14_SugarFactory" -> ("14", "Sugar Factory").
    public static (string Number, string Title) Describe(string folder)
    {
        int cut = folder.IndexOf('_');
        string number = cut > 1 && char.IsLetter(folder[0]) ? folder[1..cut] : "";
        string rest = cut >= 0 ? folder[(cut + 1)..] : folder;
        string part = "";
        if (rest.Length > 1 && char.IsDigit(rest[0]))
        {
            part = " " + rest[0];
            rest = rest[1..];
        }
        var title = new System.Text.StringBuilder();
        for (int i = 0; i < rest.Length; i++)
        {
            char c = rest[i];
            if (c == '_')
                c = ' ';
            else if (i > 0 && char.IsUpper(c) && char.IsLower(rest[i - 1]))
                title.Append(' ');
            title.Append(c);
        }
        return (number, title.ToString().Trim() + part);
    }

    public static Mh2Level Build(Mh2FileSystem files, string level, Mh2ModelReader reader)
    {
        var names = new HashNames();
        var errors = new List<string>();
        string Tex(string mdlOrBsp) => Path.ChangeExtension(mdlOrBsp, ".tex");

        // Texture files and the one each falls back to: scenery -> level models -> global models.
        var dictionaries = new Dictionary<uint, string>();
        var parents = new Dictionary<uint, uint>();
        uint Dictionary(string path)
        {
            uint hash = Joaat.Hash(path);
            if (files.FileExists(path))
                dictionaries[hash] = path;
            names.Add(path);
            return hash;
        }
        uint globalTextures = Dictionary(Path.Combine("global", "gmodelspc.tex"));
        string levelModels = files.LevelFile(level, "modelspc.mdl");
        uint levelTextures = Dictionary(Tex(levelModels));
        uint sceneTextures = Dictionary(files.LevelFile(level, "scene1_pc.tex"));
        parents[sceneTextures] = levelTextures;
        parents[levelTextures] = globalTextures;

        // Records of the global files first: the level's own win.
        var glg = files.AllFiles.Where(p => p.StartsWith("global", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".glg", StringComparison.OrdinalIgnoreCase))
            .Concat(files.AllFiles.Where(p => p.StartsWith(files.LevelFile(level, ""), StringComparison.OrdinalIgnoreCase)
                && p.EndsWith(".glg", StringComparison.OrdinalIgnoreCase)))
            .Select(files.ReadFile).OfType<byte[]>();
        var records = Mh2Placements.ReadRecords(glg);
        reader.Translucent = records.Values.Where(r => r.Model is not null && r.Flags.Contains("TRANSPARENT"))
            .Select(r => Joaat.Hash(r.Model!)).ToHashSet();

        var archetypes = new Dictionary<uint, Archetype>();
        var modelFiles = new Dictionary<uint, string>();
        void AddArchetype(string name, ModelData model, string path, uint textures)
        {
            if (archetypes.ContainsKey(model.NameHash))
                return;
            if (name.Length > 0)
                names.Add(name);
            modelFiles[model.NameHash] = path;
            var center = (model.BoundsMin + model.BoundsMax) * 0.5f;
            archetypes[model.NameHash] = new Archetype
            {
                NameHash = model.NameHash,
                BoundsMin = model.BoundsMin,
                BoundsMax = model.BoundsMax,
                SphereCenter = center,
                SphereRadius = Vector3.Distance(center, model.BoundsMax),
                LodDistance = DrawDistance,
                TextureDictionaryHash = textures,
                AssetType = ArchetypeAssetType.Drawable,
                AssetNameHash = model.NameHash,
            };
        }

        // Scenery: every sector at its place.
        var maps = new List<(MapData, string)>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        int sectors = 0;
        foreach (string path in Mh2ModelReader.SceneFiles(files, level))
        {
            var entities = new List<MapEntity>();
            string prefix = Mh2ModelReader.SectorPrefix(path);
            try
            {
                foreach (var (hash, model) in reader.ReadModels(path).OrderBy(m => m.Key))
                {
                    AddArchetype("", model, path, sceneTextures);
                    entities.Add(Entity(hash, Vector3.Zero, Quaternion.Identity));
                    min = Vector3.Min(min, model.BoundsMin);
                    max = Vector3.Max(max, model.BoundsMax);
                }
                for (int i = 0; i < entities.Count; i++)
                    names.Add($"{prefix}_{i:D3}");
            }
            catch (InvalidDataException ex)
            {
                errors.Add(ex.Message);
            }
            sectors += entities.Count;
            maps.Add((MapOf(path, entities, min, max), path));
        }

        // Models: the level's file, then the global ones (weapons, characters).
        var modelSources = new List<string> { levelModels };
        modelSources.AddRange(files.AllFiles.Where(p => p.StartsWith("global", StringComparison.OrdinalIgnoreCase)
            && p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)));
        var known = new Dictionary<uint, (string Path, uint Textures)>();
        var allModels = new List<Mh2ModelEntry>();
        foreach (string path in modelSources.Where(files.FileExists))
        {
            uint textures = files.FileExists(Tex(path)) ? Dictionary(Tex(path)) : globalTextures;
            if (textures != globalTextures)
                parents.TryAdd(textures, globalTextures);
            try
            {
                foreach (uint hash in reader.ReadModels(path).Keys)
                {
                    if (!known.TryAdd(hash, (path, textures)))
                        continue;
                    string name = reader.NameOf(hash) ?? $"0x{hash:X8}";
                    names.Add(name);
                    allModels.Add(new Mh2ModelEntry(name, path, hash, textures));
                }
            }
            catch (InvalidDataException ex)
            {
                errors.Add(ex.Message);
            }
        }

        // Objects placed in the level.
        var placed = new List<MapEntity>();
        var placements = new Dictionary<MapEntity, (Mh2Placement, Mh2Record)>(ReferenceEqualityComparer.Instance);
        int missing = 0;
        (Vector3, Quaternion)? start = null;
        var candidates = new List<(Mh2Placement, Mh2Record, ModelData, string, uint)>();
        string instPath = files.LevelFile(level, "entity_pc.inst");
        if (files.ReadFile(instPath) is { } inst)
        {
            try
            {
                foreach (var placement in Mh2Placements.Read(inst, instPath))
                {
                    if (start is null && placement.Class.Equals("Player_Inst", StringComparison.OrdinalIgnoreCase))
                        start = (placement.Position, Turn(placement.Rotation));
                    if (!records.TryGetValue(placement.Record, out var record) || record.Model is null
                        || record.Class is { } kind && CharacterClasses.Contains(kind) || record.Flags.Contains("ADDITIVEBLEND")
                        || HelperModels.Contains(record.Model)
                        // The level's own sky, a box around it: NodeRunner draws its sky.
                        || record.Model.StartsWith("skybox", StringComparison.OrdinalIgnoreCase)
                        // Placed by the level's scripts while playing: the file leaves them at the origin.
                        || placement.Position == Vector3.Zero)
                        continue;
                    uint hash = Joaat.Hash(record.Model);
                    if (!known.TryGetValue(hash, out var source))
                    {
                        missing++;
                        continue;
                    }
                    var model = reader.ReadModels(source.Path)[hash];
                    candidates.Add((placement, record, model, source.Path, source.Textures));
                }
                foreach (var (placement, record, model, path, textures) in ShownInPlay(candidates))
                {
                    AddArchetype(record.Model!, model, path, textures);
                    names.Add(placement.Name);
                    names.Add(placement.Record);
                    var entity = Entity(model.NameHash, placement.Position, Turn(placement.Rotation));
                    placed.Add(entity);
                    placements[entity] = (placement, record);
                }
            }
            catch (InvalidDataException ex)
            {
                errors.Add(ex.Message);
            }
        }
        maps.Add((MapOf(instPath, placed, min, max), instPath));

        var built = new Mh2Level
        {
            Name = level,
            Library = MapLibrary.FromMaps(archetypes.Values, maps),
            Models = ModelCatalog.FromIndex(modelFiles, new Dictionary<uint, string>(), new Dictionary<uint, string>()),
            Textures = new TextureCatalog(dictionaries, parents),
            Names = names,
            BoundsMin = min,
            BoundsMax = max,
            SectorCount = sectors,
            ObjectCount = placed.Count,
            PlayerStart = start,
            MissingModels = missing,
            Placements = placements,
            AllModels = allModels,
        };
        built.Errors.AddRange(errors);
        return built;
    }

    // What the level shows while playing, without the other states of an object kept at the same place (dry and wet
    // floor, still and moving belt...: the first one of the file is shown).
    private static List<(Mh2Placement Placement, Mh2Record Record, ModelData Model, string Path, uint Textures)> ShownInPlay(
        List<(Mh2Placement Placement, Mh2Record Record, ModelData Model, string Path, uint Textures)> candidates)
    {
        var kept = new List<(Mh2Placement Placement, Mh2Record Record, ModelData Model, string Path, uint Textures)>();
        var taken = new Dictionary<(int, int, int), List<(Vector3 Min, Vector3 Max)>>();
        foreach (var candidate in candidates)
        {
            // Same place, same size (two parts of a truck share a place but not a size).
            var p = candidate.Placement.Position;
            var key = ((int)MathF.Round(p.X * 100f), (int)MathF.Round(p.Y * 100f), (int)MathF.Round(p.Z * 100f));
            var box = WorldBox(candidate.Placement, candidate.Model);
            if (!taken.TryGetValue(key, out var there))
                taken[key] = there = [];
            if (there.Any(b => SameSize(b, box)))
                continue;
            there.Add(box);
            kept.Add(candidate);
        }
        return kept;
    }

    private static bool SameSize((Vector3 Min, Vector3 Max) a, (Vector3 Min, Vector3 Max) b)
    {
        static float Volume(Vector3 size) => MathF.Max(size.X, 0.01f) * MathF.Max(size.Y, 0.01f) * MathF.Max(size.Z, 0.01f);
        var common = Vector3.Max(Vector3.Min(a.Max, b.Max) - Vector3.Max(a.Min, b.Min), Vector3.Zero);
        return Volume(common) >= 0.7f * MathF.Max(Volume(a.Max - a.Min), Volume(b.Max - b.Min));
    }

    private static (Vector3 Min, Vector3 Max) WorldBox(Mh2Placement placement, ModelData model)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var turn = Turn(placement.Rotation);
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? model.BoundsMin.X : model.BoundsMax.X, (i & 2) == 0 ? model.BoundsMin.Y : model.BoundsMax.Y,
                (i & 4) == 0 ? model.BoundsMin.Z : model.BoundsMax.Z);
            var world = placement.Position + Vector3.Transform(corner, turn);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
        return (min, max);
    }

    // How a placement turns its model: the inverse of the rotation stored in the .inst file (checked on the ceiling
    // lights, whose stored rotation also turns the model upright).
    private static Quaternion Turn(Quaternion stored) => Quaternion.Conjugate(stored);

    private static MapEntity Entity(uint archetype, Vector3 position, Quaternion rotation) => new()
    {
        ArchetypeHash = archetype,
        Position = position,
        // Stored inverted, as in the GTA V maps.
        StoredRotation = Quaternion.Conjugate(rotation),
        Scale = Vector3.One,
        LodDistance = DrawDistance,
        LodLevel = LodLevel.OrphanHd,
    };

    private static MapData MapOf(string path, List<MapEntity> entities, Vector3 min, Vector3 max) => new()
    {
        NameHash = Joaat.Hash(path),
        Entities = entities,
        EntitiesExtentsMin = entities.Count == 0 ? Vector3.Zero : min,
        EntitiesExtentsMax = entities.Count == 0 ? Vector3.Zero : max,
        StreamingExtentsMin = entities.Count == 0 ? Vector3.Zero : min - new Vector3(DrawDistance),
        StreamingExtentsMax = entities.Count == 0 ? Vector3.Zero : max + new Vector3(DrawDistance),
    };
}

// A model of a .mdl file: its name, its file, its name hash and the textures it uses.
public sealed record Mh2ModelEntry(string Name, string Path, uint Hash, uint Textures);
