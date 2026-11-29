using System.Numerics;
using System.Text;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Native.Compression;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// A model of a place's ".wvd" file: the file and its bounds (Z-up, around the model's own origin).
public readonly record struct RdrModelEntry(string Path, Vector3 BoundsMin, Vector3 BoundsMax);

// What the names alone do not tell: the ".wvd" file holding each model of the places (a file holds many, under their
// name hashes only), and the shared dictionary holding each texture of the pool ("mapres.rpf\mapres\smic_*.wtd",
// "swall.wtd", the characters' "fragmenttexturelist.wtd"). Built by opening those files (a few seconds), so kept in a
// file and rebuilt only when the archives change.
public sealed class RdrIndex
{
    private const uint Magic = 0x49524E52; // "RNRI"
    private const int Version = 1;
    // Drawable: bounds of the model at 0x20 / 0x30 (game axes).
    private const int DrawableBoundsMin = 0x20, DrawableBoundsMax = 0x30;

    public required ulong Stamp { get; init; }

    public required IReadOnlyDictionary<uint, RdrModelEntry> Models { get; init; }

    public required IReadOnlyDictionary<uint, string> Textures { get; init; }

    // The models of a place file (".wvd" inside "game\redemption\territory_swall\*.rpf", not its "_med" / "_vlow"
    // versions).
    public static bool IsPlaceModelFile(string path) =>
        path.EndsWith(".wvd", StringComparison.OrdinalIgnoreCase)
        && path.Contains(@"\territory_swall\", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith("_med.wvd", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith("_vlow.wvd", StringComparison.OrdinalIgnoreCase);

    public static bool IsPoolTextureFile(string path) =>
        path.EndsWith(".wtd", StringComparison.OrdinalIgnoreCase)
        && (path.Contains(@"\mapres.rpf\", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(@"\fragmenttexturelist.wtd", StringComparison.OrdinalIgnoreCase));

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
        var modelFiles = files.AllFiles.Where(IsPlaceModelFile).Order(StringComparer.OrdinalIgnoreCase).ToList();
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
        for (int i = 0; i < modelFiles.Count; i++)
        {
            foreach (var (hash, min, max) in modelsOf[i] ?? [])
                models.TryAdd(hash, new RdrModelEntry(modelFiles[i], min, max));
        }
        var textures = new Dictionary<uint, string>();
        for (int i = 0; i < textureFiles.Count; i++)
        {
            foreach (uint hash in texturesOf[i] ?? [])
                textures.TryAdd(hash, textureFiles[i]);
        }
        return new RdrIndex { Stamp = stamp, Models = models, Textures = textures };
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
        var paths = Models.Values.Select(m => m.Path).Concat(Textures.Values).Distinct().ToList();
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
            return new RdrIndex { Stamp = stamp, Models = models, Textures = textures };
        }
        catch (Exception ex) when (ex is EndOfStreamException or IndexOutOfRangeException or IOException or FormatException)
        {
            return null;
        }
    }
}
