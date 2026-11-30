using NodeRunner.Data.Models;

namespace NodeRunner.Data.Native.Manhunt2;

// The models of a .mdl file, or the sectors of a level's scenery (.bsp), keyed by name hash.
public sealed class Mh2ModelReader(Mh2FileSystem files) : IModelReader
{
    public IReadOnlyDictionary<uint, ModelData> ReadModels(string path)
    {
        if (files.ReadFile(path) is not { } data)
            return new Dictionary<uint, ModelData>();
        var models = new Dictionary<uint, ModelData>();
        if (path.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (_, model) in Mh2Scene.Read(data, path, SectorPrefix(path)))
                models.TryAdd(model.NameHash, model);
        }
        else
        {
            foreach (var model in Mh2Models.Read(data, path).Values)
                models.TryAdd(model.NameHash, model);
        }
        return models;
    }

    // "A01_Escape_Asylum_scene1" for levels\A01_Escape_Asylum\scene1_pc.bsp.
    public static string SectorPrefix(string path)
    {
        string level = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        string scene = Path.GetFileNameWithoutExtension(path);
        if (scene.EndsWith("_pc", StringComparison.OrdinalIgnoreCase))
            scene = scene[..^3];
        return level.Length > 0 ? $"{level}_{scene}" : scene;
    }

    // The scenery files drawn for a level (scene3 is its collision world).
    public static IEnumerable<string> SceneFiles(Mh2FileSystem files, string level) =>
        new[] { "scene1_pc.bsp", "scene2_pc.bsp" }.Select(n => files.LevelFile(level, n)).Where(files.FileExists);
}
