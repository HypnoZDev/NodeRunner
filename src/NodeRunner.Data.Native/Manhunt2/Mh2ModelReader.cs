using System.Collections.Concurrent;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;

namespace NodeRunner.Data.Native.Manhunt2;

// The models of a .mdl file, or the sectors of a level's scenery (.bsp), keyed by name hash. A file holds many of
// them: each one is read once and kept.
public sealed class Mh2ModelReader(Mh2FileSystem files) : IModelReader
{
    private readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<uint, ModelData>>> _read = new(StringComparer.OrdinalIgnoreCase);

    // Models drawn see-through (TRANSPARENT in the .glg files), by name hash; set before the first read.
    public IReadOnlySet<uint> Translucent { get; set; } = new HashSet<uint>();

    public IReadOnlyDictionary<uint, ModelData> ReadModels(string path) =>
        _read.GetOrAdd(path, p => new Lazy<IReadOnlyDictionary<uint, ModelData>>(() => Load(p))).Value;

    private IReadOnlyDictionary<uint, ModelData> Load(string path)
    {
        if (files.ReadFile(path) is not { } data)
            return new Dictionary<uint, ModelData>();
        var models = new Dictionary<uint, ModelData>();
        if (path.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase))
        {
            var blend = IsAlphaScene(path) ? MeshBlendMode.Translucent : MeshBlendMode.Cutout;
            foreach (var (_, model) in Mh2Scene.Read(data, path, SectorPrefix(path), blend))
                models.TryAdd(model.NameHash, model);
        }
        else
        {
            foreach (var model in Mh2Models.Read(data, path).Values)
                models.TryAdd(model.NameHash, Translucent.Contains(model.NameHash) ? SeeThrough(model) : model);
        }
        return models;
    }

    private static ModelData SeeThrough(ModelData model) => new()
    {
        NameHash = model.NameHash,
        BoundsMin = model.BoundsMin,
        BoundsMax = model.BoundsMax,
        Meshes = model.Meshes.Select(m => Mh2Geometry.WithBlend(m, MeshBlendMode.Translucent)).ToList(),
        HiddenAtFirst = model.HiddenAtFirst,
    };

    // "A01_Escape_Asylum_scene1" for levels\A01_Escape_Asylum\scene1_pc.bsp.
    public static string SectorPrefix(string path)
    {
        string level = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        string scene = Path.GetFileNameWithoutExtension(path);
        if (scene.EndsWith("_pc", StringComparison.OrdinalIgnoreCase))
            scene = scene[..^3];
        return level.Length > 0 ? $"{level}_{scene}" : scene;
    }

    public static uint ModelHash(string name) => Joaat.Hash(name);

    private static bool IsAlphaScene(string path) =>
        Path.GetFileName(path).Equals(AlphaScene, StringComparison.OrdinalIgnoreCase);

    private const string AlphaScene = "scene2_pc.bsp";

    // The scenery files drawn for a level: the solid surfaces, then the see-through ones (scene3 is its collision world).
    public static IEnumerable<string> SceneFiles(Mh2FileSystem files, string level) =>
        new[] { "scene1_pc.bsp", AlphaScene }.Select(n => files.LevelFile(level, n)).Where(files.FileExists);
}
