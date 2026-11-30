using System.Text.RegularExpressions;
using NodeRunner.Data.Models;

namespace NodeRunner.Data.Native.Manhunt2;

// Manhunt 2's model files (.mdl, "CLMP" once decompressed): a circular list of models whose head sits at 0x20. Each
// model has a tree of bones (the first one names the model and holds where it was placed when built) and a circular
// list of parts, each one a block of triangles with its own materials (texture name offset, two colours). A part's
// vertices are in the space of its bone: they are moved by the bones from it up to the first one, not included (that
// one holds where the model was when built; a placement takes its place). Bone: parent +8, name +24, matrix to the
// parent +64 (4 x 4, rows).
public static partial class Mh2Models
{
    private const uint Magic = 0x434C4D50;
    private const int ListHead = 0x20, BoneParent = 8, BoneName = 24, BoneNameLength = 40, BoneMatrix = 64, MaterialSize = 12;

    // Every model of the file by name (the first of two with the same name is kept).
    public static Dictionary<string, ModelData> Read(byte[] data, string path)
    {
        var file = new Mh2Resource(data, Magic, path);
        var models = new Dictionary<string, ModelData>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<int>();
        for (int item = file.U32(ListHead); item != ListHead; item = file.U32(item))
        {
            if (!seen.Add(item) || !file.Holds(item, 12))
                throw new InvalidDataException($"{path} : liste des modèles abîmée.");
            int entry = file.U32(item + 8);
            string name = file.Name(file.U32(entry) + BoneName, BoneNameLength);
            if (name.Length == 0 || models.ContainsKey(name))
                continue;
            if (ReadModel(file, entry, name) is { } model)
                models[name] = model;
        }
        return models;
    }

    private static ModelData? ReadModel(Mh2Resource file, int entry, string name)
    {
        var parts = new List<(string Bone, List<ModelMesh> Meshes)>();
        int head = entry + 20;
        var seen = new HashSet<int>();
        for (int info = file.U32(head); info != head; info = file.U32(info))
        {
            if (!seen.Add(info) || !file.Holds(info, 16))
                throw new InvalidDataException($"{file.Path} : liste des morceaux de {name} abîmée.");
            string bone = file.Name(file.U32(info + 8) + BoneName, BoneNameLength);
            int part = file.U32(info + 12);
            int materials = file.U32(part), materialCount = file.U32(part + 4);
            if (materialCount < 0 || materials != 0 && !file.Holds(materials, (long)materialCount * MaterialSize))
                throw new InvalidDataException($"{file.Path} : matériaux de {name} hors du fichier.");
            string? Texture(int m) => materials != 0 && m < materialCount
                && file.Name(file.U32(materials + m * MaterialSize)) is { Length: > 0 } texture ? texture : null;
            parts.Add((bone, Mh2Geometry.Read(file, part + 32, Texture, transform: ToModel(file, file.U32(info + 8), file.U32(entry)))));
        }
        var meshes = parts.SelectMany(p => p.Meshes).ToList();
        if (meshes.Count == 0)
            return null;
        var model = Mh2Scene.Model(name, meshes);
        return Hidden(parts) is { Count: > 0 } hidden
            ? new ModelData { NameHash = model.NameHash, BoundsMin = model.BoundsMin, BoundsMax = model.BoundsMax, Meshes = meshes, HiddenAtFirst = hidden }
            : model;
    }

    // The bones from a part's bone up to the first bone (not included), as one matrix.
    private static System.Numerics.Matrix4x4 ToModel(Mh2Resource file, int bone, int root)
    {
        var matrix = System.Numerics.Matrix4x4.Identity;
        for (int depth = 0; bone != 0 && bone != root && depth < 64; depth++)
        {
            int m = bone + BoneMatrix;
            if (!file.Holds(m, 64))
                throw new InvalidDataException($"{file.Path} : os hors du fichier.");
            var local = new System.Numerics.Matrix4x4(
                file.F32(m), file.F32(m + 4), file.F32(m + 8), file.F32(m + 12),
                file.F32(m + 16), file.F32(m + 20), file.F32(m + 24), file.F32(m + 28),
                file.F32(m + 32), file.F32(m + 36), file.F32(m + 40), file.F32(m + 44),
                file.F32(m + 48), file.F32(m + 52), file.F32(m + 56), file.F32(m + 60));
            matrix *= local;
            bone = file.U32(bone + BoneParent);
        }
        return matrix;
    }

    // Parts named "<model>_L0", "_L1"... are versions of the same thing (a light on and off, a cleaner and a bloodier
    // one, a lighter one): only the most detailed is shown at first.
    private static HashSet<int>? Hidden(List<(string Bone, List<ModelMesh> Meshes)> parts)
    {
        var versions = Enumerable.Range(0, parts.Count).Where(i => VersionName().IsMatch(parts[i].Bone)).ToList();
        if (versions.Count < 2)
            return null;
        int shown = versions.MaxBy(i => parts[i].Meshes.Sum(m => m.Indices.Length));
        var hidden = new HashSet<int>();
        int first = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (i != shown && versions.Contains(i))
                for (int m = 0; m < parts[i].Meshes.Count; m++)
                    hidden.Add(first + m);
            first += parts[i].Meshes.Count;
        }
        return hidden;
    }

    [GeneratedRegex(@"_L\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionName();
}
