using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Native.Archives;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.Data.Native.Maps;

// Grass of a map file (instancedData of CMapData, rage__fwInstancedMapData): batches of tufts, whose lists are kept in
// the graphics pages of the resource.
public static class YmapGrass
{
    // rage__fwInstancedMapData at CMapData + 176: ImapLink (8), PropInstanceList (16), GrassInstanceList (32).
    private const int GrassInstanceList = 176 + 32;

    // rage__fwGrassInstanceListDef fields.
    private const int BatchSize = 96;
    private const int BatchMin = 0;
    private const int BatchMax = 16;
    private const int BatchScaleRange = 32;
    private const int BatchArchetype = 48;
    private const int BatchLodDistance = 52;
    private const int BatchFadeStart = 56;
    private const int BatchInstanceFadeRange = 60;
    private const int BatchOrientToTerrain = 64;
    private const int BatchInstances = 72;

    private static readonly string[] Structures = ["rage__fwGrassInstanceListDef", "rage__fwGrassInstanceListDef__InstanceData"];

    public static List<GrassBatch> Read(ReadOnlySpan<byte> data, ResourceHeader header)
    {
        var meta = new MetaResource(data, ResourcePages.Size(header.SystemFlags));
        int root = meta.RootBlock;
        if (root < 0 || meta.BlockStructure(root) != YmapReader.MapDataStructure)
            throw new InvalidDataException("Ce fichier n'est pas un fichier de carte (.ymap).");
        int map = meta.BlockStart(root);
        var (offset, count) = meta.ReadArray(map + GrassInstanceList, BatchSize);
        var batches = new List<GrassBatch>(count);
        if (count == 0)
            return batches;
        Require(meta, Structures[0], BatchSize);
        Require(meta, Structures[1], GrassBatch.InstanceSize);

        var d = meta.Data;
        for (int i = 0; i < count; i++)
        {
            int o = offset + i * BatchSize;
            var (instances, n) = meta.ReadArray(o + BatchInstances, GrassBatch.InstanceSize);
            if (n == 0)
                continue;
            batches.Add(new GrassBatch
            {
                ArchetypeHash = d.UInt32(o + BatchArchetype),
                Min = meta.Vector3(o + BatchMin),
                Max = meta.Vector3(o + BatchMax),
                ScaleRange = meta.Vector3(o + BatchScaleRange),
                LodDistance = d.UInt32(o + BatchLodDistance),
                FadeStart = meta.Float(o + BatchFadeStart),
                InstanceFadeRange = Math.Clamp(meta.Float(o + BatchInstanceFadeRange), 0f, 1f),
                OrientToTerrain = meta.Float(o + BatchOrientToTerrain),
                Instances = d.Bytes(instances, n * GrassBatch.InstanceSize).ToArray(),
            });
        }
        return batches;
    }

    // The structure as the file describes it, under its name hashed as written or in lower case.
    private static void Require(MetaResource meta, string name, int size)
    {
        int found = meta.StructureSize(MetaXml.LiteralHash(name));
        if (found < 0)
            found = meta.StructureSize(Hashing.Joaat.Hash(name));
        if (found != size)
            throw new InvalidDataException($"Structure {name} inattendue (taille {found}, attendue {size}).");
    }
}
