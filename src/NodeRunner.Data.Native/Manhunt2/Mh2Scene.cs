using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;

namespace NodeRunner.Data.Native.Manhunt2;

// The scenery of a Manhunt 2 level (scene1_pc.bsp, scene2_pc.bsp: "WRLD" once decompressed): a tree of sectors whose
// leaves point to blocks of triangles placed in the world. Materials: table at +0x50, count at +0x54, 12 bytes each
// (name offset, two colours). scene2_pc.bsp holds the see-through surfaces ("alpha BSP"); scene3_pc.bsp is the collision
// world, in another layout: it holds no such block.
public static class Mh2Scene
{
    private const uint Magic = 0x57524C44;
    private const int MaterialTable = 0x50, MaterialCount = 0x54, MaterialSize = 12;

    // The sectors of the file, one model each, named "<prefix>_<number>" in file order.
    public static List<(string Name, ModelData Model)> Read(byte[] data, string path, string prefix,
        MeshBlendMode blend = MeshBlendMode.Cutout)
    {
        var file = new Mh2Resource(data, Magic, path);
        int table = file.U32(MaterialTable), count = file.U32(MaterialCount);
        if (count < 0 || !file.Holds(table, (long)count * MaterialSize))
            throw new InvalidDataException($"{path} : table des matériaux hors du fichier.");
        var textures = new string?[count];
        for (int i = 0; i < count; i++)
            textures[i] = file.Name(file.U32(table + i * MaterialSize)) is { Length: > 0 } name ? name : null;

        var sectors = new List<(string, ModelData)>();
        // Leaves point 32 bytes into a block of geometry.
        foreach (int target in file.PointerTargets())
        {
            if (!Mh2Geometry.IsAt(file, target))
                continue;
            var meshes = Mh2Geometry.Read(file, target, m => m < textures.Length ? textures[m] : null, blend);
            if (meshes.Count == 0)
                continue;
            string name = $"{prefix}_{sectors.Count:D3}";
            sectors.Add((name, Model(name, meshes)));
        }
        return sectors;
    }

    internal static ModelData Model(string name, List<ModelMesh> meshes)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var mesh in meshes)
            foreach (var p in mesh.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        return new ModelData { NameHash = Joaat.Hash(name), BoundsMin = min, BoundsMax = max, Meshes = meshes };
    }
}
