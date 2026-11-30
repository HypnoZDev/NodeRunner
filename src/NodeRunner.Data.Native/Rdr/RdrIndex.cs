using System.Numerics;
using System.Text;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Native.Compression;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// A model of a place's ".wvd" file: the file and its bounds (Z-up, around the model's own origin).
public readonly record struct RdrModelEntry(string Path, Vector3 BoundsMin, Vector3 BoundsMax);

// A piece of ground (".wvd" of terrainlodres.rpf, already where it stands): its file, its level of detail (the folder
// "resource_<level>"), its name hash in the file (the same in every level) and its bounds.
public readonly record struct RdrTerrainEntry(string Path, int Level, uint Hash, Vector3 BoundsMin, Vector3 BoundsMax);

// What the names alone do not tell: the ".wvd" file holding each model of the places (a file holds many, under their
// name hashes only), the pieces of ground and their bounds, the plants' and props' models and their bounds, and the shared
// dictionary holding each texture of the pool
// ("mapres.rpf\mapres\smic_*.wtd", "swall.wtd", the characters' "fragmenttexturelist.wtd"). Built by opening those
// files (a few seconds), so kept in a file and rebuilt only when the archives change.
public sealed class RdrIndex
{
    private const uint Magic = 0x49524E52; // "RNRI"
    private const int Version = 6;
    // Drawable: bounds of the model at 0x20 / 0x30 (game axes).
    private const int DrawableBoundsMin = 0x20, DrawableBoundsMax = 0x30;

    public required ulong Stamp { get; init; }

    public required IReadOnlyDictionary<uint, RdrModelEntry> Models { get; init; }

    public required IReadOnlyDictionary<uint, string> Textures { get; init; }

    public IReadOnlyList<RdrTerrainEntry> Terrain { get; init; } = [];

    // Fragment of each plant species of the vegetation files and of each prop the sector files place, by the hash of its
    // name.
    public IReadOnlyDictionary<uint, RdrModelEntry> Fragments { get; init; } = new Dictionary<uint, RdrModelEntry>();

    public static bool IsVegetationFile(string path) =>
        path.EndsWith("_spd.wsp", StringComparison.OrdinalIgnoreCase)
        && path.Contains(@"\treeres.rpf\", StringComparison.OrdinalIgnoreCase);

    // The models of a place file (".wvd" inside "game\redemption\territory_swall\*.rpf", not its "_med" / "_vlow"
    // versions).
    public static bool IsPlaceModelFile(string path) =>
        path.EndsWith(".wvd", StringComparison.OrdinalIgnoreCase)
        && path.Contains(@"\territory_swall\", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith("_med.wvd", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith("_vlow.wvd", StringComparison.OrdinalIgnoreCase);

    // Ground files of the levels of detail 0 to 3 (level 4 is a placeholder), -1 for any other file.
    public static int TerrainLevel(string path)
    {
        const string Folder = @"\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_";
        int at = path.IndexOf(Folder, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || !path.EndsWith(".wvd", StringComparison.OrdinalIgnoreCase) || at + Folder.Length >= path.Length)
            return -1;
        int level = path[at + Folder.Length] - '0';
        return level is >= 0 and <= 3 ? level : -1;
    }

    public static bool IsPoolTextureFile(string path) =>
        path.EndsWith(".wtd", StringComparison.OrdinalIgnoreCase)
        && (path.Contains(@"\mapres.rpf\", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(@"\fragmenttexturelist.wtd", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\grassres.rpf\", StringComparison.OrdinalIgnoreCase));

    // Identifies the state of the game's archives: their paths, sizes and dates.
    public static ulong StampOf(string gameFolder, IEnumerable<string> archives)
    {
        var text = new StringBuilder();
        foreach (string archive in archives.Order(StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(Path.Combine(gameFolder, archive));
            text.Append(archive.ToLowerInvariant()).Append('|').Append(info.Exists ? info.Length : -1).Append('|')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('\n');
        }
        return XxHash64.Hash(Encoding.UTF8.GetBytes(text.ToString()));
    }

    public static RdrIndex Build(RdrFileSystem files, ulong stamp, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var modelFiles = files.AllFiles.Where(p => IsPlaceModelFile(p) || TerrainLevel(p) >= 0).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var textureFiles = files.AllFiles.Where(IsPoolTextureFile).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var modelsOf = new List<(uint Hash, Vector3 Min, Vector3 Max)>?[modelFiles.Count];
        var texturesOf = new uint[]?[textureFiles.Count];
        int done = 0, total = modelFiles.Count + textureFiles.Count;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            CancellationToken = cancel,
        };
        Parallel.For(0, total, options, i =>
        {
            try
            {
                if (i < modelFiles.Count)
                    modelsOf[i] = ReadModels(files, modelFiles[i]);
                else
                    texturesOf[i - modelFiles.Count] = ReadTextureHashes(files, textureFiles[i - modelFiles.Count]);
            }
            catch (InvalidDataException)
            {
                // A damaged file only leaves its models or textures out.
            }
            int count = Interlocked.Increment(ref done);
            if (count % 200 == 0)
                progress?.Report($"Index des modèles et des textures ({count} / {total})");
        });

        var models = new Dictionary<uint, RdrModelEntry>();
        var terrain = new List<RdrTerrainEntry>();
        for (int i = 0; i < modelFiles.Count; i++)
        {
            int level = TerrainLevel(modelFiles[i]);
            foreach (var (hash, min, max) in modelsOf[i] ?? [])
            {
                if (level >= 0)
                    terrain.Add(new RdrTerrainEntry(modelFiles[i], level, hash, min, max));
                else
                    models.TryAdd(hash, new RdrModelEntry(modelFiles[i], min, max));
            }
        }
        var textures = new Dictionary<uint, string>();
        for (int i = 0; i < textureFiles.Count; i++)
        {
            foreach (uint hash in texturesOf[i] ?? [])
                textures.TryAdd(hash, textureFiles[i]);
        }
        return new RdrIndex { Stamp = stamp, Models = models, Textures = textures, Terrain = terrain, Fragments = ReadFragments(files) };
    }

    // The species of every vegetation file and the props of every sector file, then the bounds of their fragments (the
    // drawable at 0xB4).
    private static Dictionary<uint, RdrModelEntry> ReadFragments(RdrFileSystem files)
    {
        var species = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in files.AllFiles.Where(p => IsVegetationFile(p) || p.EndsWith(".wsi", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (files.ReadResource(path) is not { } resource)
                    continue;
                var res = new Resource(resource.Data, resource.SystemSize);
                species.UnionWith(IsVegetationFile(path)
                    ? RdrTrees.Read(res).Select(t => t.Model)
                    : RdrSector.Read(res).Where(p => p.Prop).Select(p => p.Name));
            }
            catch (InvalidDataException)
            {
            }
        }
        var fragments = files.EnumerateFiles(".wft")
            .GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<uint, RdrModelEntry>();
        foreach (string model in species)
        {
            if (!fragments.TryGetValue(model, out var path))
                continue;
            try
            {
                if (files.ReadResource(path) is not { } resource)
                    continue;
                var res = new Resource(resource.Data, resource.SystemSize);
                int drawable = res.Pointer(0xB4);
                if (drawable < 0)
                    continue;
                var a = RdrDrawables.ToZUp(res.Vector(drawable + DrawableBoundsMin));
                var b = RdrDrawables.ToZUp(res.Vector(drawable + DrawableBoundsMax));
                found[Joaat.Hash(model)] = new RdrModelEntry(path, Vector3.Min(a, b), Vector3.Max(a, b));
            }
            catch (InvalidDataException)
            {
            }
        }
        return found;
    }

    private static List<(uint, Vector3, Vector3)> ReadModels(RdrFileSystem files, string path)
    {
        var result = new List<(uint, Vector3, Vector3)>();
        if (files.ReadResource(path) is not { } resource)
            return result;
        var res = new Resource(resource.Data, resource.SystemSize);
        int hashes = res.Pointer(0x18);
        int i = 0;
        foreach (int drawable in res.Pointers(0x20))
        {
            uint hash = res.UInt(hashes + i++ * 4);
            if (drawable < 0 || hash == 0)
                continue;
            var a = RdrDrawables.ToZUp(res.Vector(drawable + DrawableBoundsMin));
            var b = RdrDrawables.ToZUp(res.Vector(drawable + DrawableBoundsMax));
            result.Add((hash, Vector3.Min(a, b), Vector3.Max(a, b)));
        }
        return result;
    }

    // A texture dictionary's name hashes (at 0x10, count at 0x14), without reading its textures.
    private static uint[] ReadTextureHashes(RdrFileSystem files, string path)
    {
        if (files.ReadResource(path) is not { } resource)
            return [];
        var res = new Resource(resource.Data, resource.SystemSize);
        int hashes = res.Pointer(0x10);
        int count = res.UShort(0x14);
        if (hashes < 0)
            return [];
        var result = new uint[count];
        for (int i = 0; i < count; i++)
            result[i] = res.UInt(hashes + i * 4);
        return result;
    }

    public void Save(Stream output)
    {
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(Stamp);
        var paths = Models.Values.Select(m => m.Path).Concat(Textures.Values).Concat(Terrain.Select(t => t.Path))
            .Concat(Fragments.Values.Select(p => p.Path)).Distinct().ToList();
        var pathIndex = paths.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => x.i);
        writer.Write(paths.Count);
        foreach (string path in paths)
            writer.Write(path);
        writer.Write(Models.Count);
        foreach (var (hash, model) in Models)
        {
            writer.Write(hash);
            writer.Write(pathIndex[model.Path]);
            foreach (var v in new[] { model.BoundsMin, model.BoundsMax })
            {
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
            }
        }
        writer.Write(Textures.Count);
        foreach (var (hash, path) in Textures)
        {
            writer.Write(hash);
            writer.Write(pathIndex[path]);
        }
        writer.Write(Fragments.Count);
        foreach (var (hash, plant) in Fragments)
        {
            writer.Write(hash);
            writer.Write(pathIndex[plant.Path]);
            foreach (var v in new[] { plant.BoundsMin, plant.BoundsMax })
            {
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
            }
        }
        writer.Write(Terrain.Count);
        foreach (var piece in Terrain)
        {
            writer.Write(pathIndex[piece.Path]);
            writer.Write(piece.Level);
            writer.Write(piece.Hash);
            foreach (var v in new[] { piece.BoundsMin, piece.BoundsMax })
            {
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
            }
        }
    }

    // Null if the file is not an index, is damaged or was made for other archives.
    public static RdrIndex? Load(Stream input, ulong stamp)
    {
        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version || reader.ReadUInt64() != stamp)
                return null;
            int pathCount = reader.ReadInt32();
            if (pathCount < 0 || pathCount > 1_000_000)
                return null;
            var paths = new string[pathCount];
            for (int i = 0; i < pathCount; i++)
                paths[i] = reader.ReadString();
            int modelCount = reader.ReadInt32();
            if (modelCount < 0 || modelCount > 10_000_000)
                return null;
            var models = new Dictionary<uint, RdrModelEntry>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                uint hash = reader.ReadUInt32();
                string path = paths[reader.ReadInt32()];
                var min = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var max = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                models[hash] = new RdrModelEntry(path, min, max);
            }
            int textureCount = reader.ReadInt32();
            if (textureCount < 0 || textureCount > 10_000_000)
                return null;
            var textures = new Dictionary<uint, string>(textureCount);
            for (int i = 0; i < textureCount; i++)
            {
                uint hash = reader.ReadUInt32();
                textures[hash] = paths[reader.ReadInt32()];
            }
            int plantCount = reader.ReadInt32();
            if (plantCount < 0 || plantCount > 1_000_000)
                return null;
            var plants = new Dictionary<uint, RdrModelEntry>(plantCount);
            for (int i = 0; i < plantCount; i++)
            {
                uint hash = reader.ReadUInt32();
                string path = paths[reader.ReadInt32()];
                var min = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var max = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                plants[hash] = new RdrModelEntry(path, min, max);
            }
            int terrainCount = reader.ReadInt32();
            if (terrainCount < 0 || terrainCount > 10_000_000)
                return null;
            var terrain = new List<RdrTerrainEntry>(terrainCount);
            for (int i = 0; i < terrainCount; i++)
            {
                string path = paths[reader.ReadInt32()];
                int level = reader.ReadInt32();
                uint hash = reader.ReadUInt32();
                var min = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var max = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                terrain.Add(new RdrTerrainEntry(path, level, hash, min, max));
            }
            return new RdrIndex { Stamp = stamp, Models = models, Textures = textures, Terrain = terrain, Fragments = plants };
        }
        catch (Exception ex) when (ex is EndOfStreamException or IndexOutOfRangeException or IOException or FormatException)
        {
            return null;
        }
    }
}
