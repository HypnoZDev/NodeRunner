using System.Buffers.Binary;
using System.Numerics;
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

    // A grass map file with other batches: the given file's own batches and lists replaced, its box and streaming box
    // fitted to the new batches (streaming: as far around as they are drawn, as the game's files), everything else kept.
    // The lists go to the system pages with the rest (the game reads them from there too). nameHash: a new name for the
    // map (a project's own grass file made from a game one).
    public static (byte[] Content, uint SystemPageFlags) Write(ReadOnlySpan<byte> data, ResourceHeader header, IReadOnlyList<GrassBatch> batches,
        uint? nameHash = null)
    {
        var document = MetaDocument.Read(data, ResourcePages.Size(header.SystemFlags));
        int root = document.RootBlock;
        if (root < 0 || root >= document.Blocks.Count || document.Blocks[root].Structure != YmapReader.MapDataStructure)
            throw new InvalidDataException("Ce fichier n'est pas un fichier de carte (.ymap).");
        uint listStructure = Find(document, Structures[0], BatchSize);
        uint tuftStructure = Find(document, Structures[1], GrassBatch.InstanceSize);
        var mapData = document.Blocks[root].Data;
        ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(mapData.AsSpan(GrassInstanceList));
        var (listBlock, listOffset) = MetaDocument.DecodePointer(pointer);
        if (pointer == 0 || listBlock < 0 || listBlock >= document.Blocks.Count || document.Blocks[listBlock].Structure != listStructure)
            throw new InvalidDataException("Liste des lots d'herbe introuvable.");
        var template = document.Blocks[listBlock].Data.AsSpan(listOffset, BatchSize).ToArray();

        // The lists of tufts are the last blocks of the game's grass files, each referred to by its batch only: taken
        // away and made again.
        int firstTufts = document.Blocks.FindIndex(b => b.Structure == tuftStructure);
        if (firstTufts >= 0)
        {
            if (firstTufts <= listBlock || document.Blocks.Skip(firstTufts).Any(b => b.Structure != tuftStructure))
                throw new InvalidDataException("Disposition des listes d'herbe inattendue.");
            document.Blocks.RemoveRange(firstTufts, document.Blocks.Count - firstTufts);
        }

        var list = new byte[batches.Count * BatchSize];
        var entitiesMin = new Vector3(float.MaxValue);
        var entitiesMax = new Vector3(float.MinValue);
        var streamingMin = new Vector3(float.MaxValue);
        var streamingMax = new Vector3(float.MinValue);
        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            if (batch.Count == 0 || batch.Count > ushort.MaxValue)
                throw new InvalidDataException($"Lot d'herbe n° {i + 1} : {batch.Count} touffes.");
            var item = list.AsSpan(i * BatchSize, BatchSize);
            template.CopyTo(item);
            WriteVector(item[BatchMin..], batch.Min);
            WriteVector(item[BatchMax..], batch.Max);
            WriteVector(item[BatchScaleRange..], batch.ScaleRange);
            BinaryPrimitives.WriteUInt32LittleEndian(item[BatchArchetype..], batch.ArchetypeHash);
            BinaryPrimitives.WriteUInt32LittleEndian(item[BatchLodDistance..], (uint)MathF.Round(batch.LodDistance));
            BinaryPrimitives.WriteSingleLittleEndian(item[BatchFadeStart..], batch.FadeStart);
            BinaryPrimitives.WriteSingleLittleEndian(item[BatchInstanceFadeRange..], batch.InstanceFadeRange);
            BinaryPrimitives.WriteSingleLittleEndian(item[BatchOrientToTerrain..], batch.OrientToTerrain);
            document.Blocks.Add(new MetaDocument.Block(tuftStructure, batch.Instances[..(batch.Count * GrassBatch.InstanceSize)]));
            BinaryPrimitives.WriteUInt64LittleEndian(item[BatchInstances..], MetaDocument.Pointer(document.Blocks.Count - 1, 0));
            BinaryPrimitives.WriteUInt16LittleEndian(item[(BatchInstances + 8)..], (ushort)batch.Count);
            BinaryPrimitives.WriteUInt16LittleEndian(item[(BatchInstances + 10)..], (ushort)batch.Count);

            entitiesMin = Vector3.Min(entitiesMin, batch.Min);
            entitiesMax = Vector3.Max(entitiesMax, batch.Max);
            var reach = new Vector3(batch.LodDistance, batch.LodDistance, 0f);
            streamingMin = Vector3.Min(streamingMin, batch.Min - reach);
            streamingMax = Vector3.Max(streamingMax, batch.Max + reach);
        }
        document.Blocks[listBlock].Data = list;
        var field = mapData.AsSpan(GrassInstanceList);
        BinaryPrimitives.WriteUInt64LittleEndian(field, batches.Count == 0 ? 0 : MetaDocument.Pointer(listBlock, 0));
        BinaryPrimitives.WriteUInt16LittleEndian(field[8..], (ushort)batches.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(field[10..], (ushort)batches.Count);
        if (batches.Count > 0)
        {
            WriteVector(mapData.AsSpan(YmapReader.MapStreamingMin), streamingMin);
            WriteVector(mapData.AsSpan(YmapReader.MapStreamingMax), streamingMax);
            WriteVector(mapData.AsSpan(YmapReader.MapEntitiesMin), entitiesMin);
            WriteVector(mapData.AsSpan(YmapReader.MapEntitiesMax), entitiesMax);
        }
        if (nameHash is { } name)
            BinaryPrimitives.WriteUInt32LittleEndian(mapData.AsSpan(8), name);
        return document.Write();
    }

    private static void WriteVector(Span<byte> at, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(at, v.X);
        BinaryPrimitives.WriteSingleLittleEndian(at[4..], v.Y);
        BinaryPrimitives.WriteSingleLittleEndian(at[8..], v.Z);
    }

    // The hash under which the file names a structure, checked against its size.
    private static uint Find(MetaDocument document, string name, int size)
    {
        foreach (uint hash in new[] { MetaXml.LiteralHash(name), Hashing.Joaat.Hash(name) })
        {
            if (document.FindStructure(hash) is { } info)
                return info.Size == size ? hash : throw new InvalidDataException($"Structure {name} inattendue (taille {info.Size}, attendue {size}).");
        }
        throw new InvalidDataException($"Structure {name} absente.");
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
