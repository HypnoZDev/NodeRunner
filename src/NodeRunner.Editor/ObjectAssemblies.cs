using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NodeRunner.Editor;

// A group of objects saved under a name (a table and its chairs...) to be placed again in any project. Positions are
// relative to the middle of the group's base, as for Ctrl+C.
public sealed record ObjectAssembly(string Name, IReadOnlyList<CopiedObject> Objects, IReadOnlyList<string> ModelNames)
{
    public string? FilePath { get; init; }
}

// One .nrassembly file (JSON) per assembly in a folder shared by every project.
public static class ObjectAssemblies
{
    public const string Extension = ".nrassembly";
    private const int FormatVersion = 1;

    public static List<ObjectAssembly> ReadAll(string folder)
    {
        var assemblies = new List<ObjectAssembly>();
        if (!Directory.Exists(folder))
            return assemblies;
        foreach (string file in Directory.EnumerateFiles(folder, "*" + Extension))
        {
            try
            {
                if (Read(File.ReadAllText(file)) is { } assembly)
                    assemblies.Add(assembly with { FilePath = file });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
            }
        }
        assemblies.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return assemblies;
    }

    // Writes the assembly to folder (a name already used is replaced); returns the file written.
    public static string Save(string folder, ObjectAssembly assembly)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, FileName(assembly.Name) + Extension);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, Write(assembly), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
        return path;
    }

    public static string Write(ObjectAssembly assembly)
    {
        var objects = new JsonArray();
        for (int i = 0; i < assembly.Objects.Count; i++)
        {
            var o = assembly.Objects[i];
            objects.Add(new JsonObject
            {
                ["model"] = i < assembly.ModelNames.Count ? assembly.ModelNames[i] : "",
                ["hash"] = o.ArchetypeHash,
                ["offset"] = new JsonArray(o.Offset.X, o.Offset.Y, o.Offset.Z),
                ["rotation"] = new JsonArray(o.Orientation.X, o.Orientation.Y, o.Orientation.Z, o.Orientation.W),
                ["scale"] = new JsonArray(o.Scale.X, o.Scale.Y, o.Scale.Z),
            });
        }
        var root = new JsonObject { ["version"] = FormatVersion, ["name"] = assembly.Name, ["objects"] = objects };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static ObjectAssembly? Read(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["objects"] is not JsonArray list)
            return null;
        string name = root["name"]?.GetValue<string>() ?? "";
        var objects = new List<CopiedObject>();
        var names = new List<string>();
        foreach (var node in list)
        {
            if (node is not JsonObject o)
                continue;
            float[] offset = Floats(o["offset"], 3), rotation = Floats(o["rotation"], 4), scale = Floats(o["scale"], 3);
            uint hash = o["hash"]?.GetValue<uint>() ?? throw new FormatException();
            objects.Add(new CopiedObject(hash,new Vector3(offset[0], offset[1], offset[2]),
                new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]), new Vector3(scale[0], scale[1], scale[2])));
            names.Add(o["model"]?.GetValue<string>() ?? "");
        }
        return objects.Count == 0 || name.Length == 0 ? null : new ObjectAssembly(name, objects, names);
    }

    private static float[] Floats(JsonNode? node, int count)
    {
        if (node is not JsonArray array || array.Count != count)
            throw new FormatException();
        return [.. array.Select(v => v!.GetValue<float>())];
    }

    // The name as a file name: characters Windows refuses become "_".
    public static string FileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string clean = new([.. name.Trim().Select(c => invalid.Contains(c) ? '_' : c)]);
        return clean.Length == 0 ? "assemblage" : clean;
    }
}
