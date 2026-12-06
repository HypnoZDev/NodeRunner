using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.Maps;

// A tuft painted by hand: its model, where it stands, the slope of the ground under it (normal x and y, 0 to 255 for
// -1 to 1), the colour of the ground (RGB) and its size (0 to 255 within the kind's ScaleRange).
public readonly record struct GrassTuft(long Id, uint Archetype, Vector3 Position, byte SlopeX, byte SlopeY, byte Red, byte Green, byte Blue,
    byte Scale);

// How a kind of tuft is drawn, as in the game's batches of that model (copied into the batches made for painted tufts).
public sealed record GrassKind(uint Archetype, Vector3 ScaleRange, float LodDistance, float FadeStart, float InstanceFadeRange,
    float OrientToTerrain)
{
    public static GrassKind Of(GrassBatch batch) => new(batch.ArchetypeHash, batch.ScaleRange, batch.LodDistance, batch.FadeStart,
        batch.InstanceFadeRange, batch.OrientToTerrain);
}

// The grass changes of a project, by grass map file (its game path; ProjectFile for the project's own grass file):
// tufts of the game file taken away (by batch and number in the file) and tufts painted. Saved next to the project
// (herbe.json); each changed file is written again from the game's with these changes.
public sealed class GrassEdits
{
    public const string FileName = "herbe.json";

    // Key of the project's own grass file, for tufts painted where the game has no grass file.
    public const string ProjectFile = "";

    // Tufts painted together are put in batches of at most this many, over squares of this size (m).
    public const int MaxBatchTufts = 4096;
    public const float BatchCell = 32f;

    private const int Format = 1;

    private sealed class FileChanges
    {
        public readonly HashSet<long> Removed = [];
        public readonly Dictionary<long, GrassTuft> Added = [];
    }

    private readonly Dictionary<string, FileChanges> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, GrassKind> _kinds = [];
    private readonly Dictionary<string, int> _fileRevisions = new(StringComparer.OrdinalIgnoreCase);

    // Incremented on every change (savers and the grass layer compare it).
    public int Revision { get; private set; }

    public bool IsEmpty => _files.Count == 0;

    public IReadOnlyCollection<string> Files => _files.Keys;

    public IReadOnlyDictionary<uint, GrassKind> Kinds => _kinds;

    // A tuft of a game file: its batch and its number in the batch.
    public static long Ref(int batch, int instance) => (long)batch << 32 | (uint)instance;

    // Drawn at random: tufts painted at the same time on two computers of an Online session never share one.
    public static long NewId() => Random.Shared.NextInt64(1, long.MaxValue);

    public bool Has(string file) => _files.ContainsKey(file);

    // Changes with every change to the file (0 for a file never changed).
    public int RevisionOf(string file) => _fileRevisions.GetValueOrDefault(file);

    public IEnumerable<GrassTuft> AddedIn(string file) => _files.TryGetValue(file, out var c) ? c.Added.Values : [];

    public bool IsRemoved(string file, long reference) => _files.TryGetValue(file, out var c) && c.Removed.Contains(reference);

    public int RemovedCount(string file) => _files.TryGetValue(file, out var c) ? c.Removed.Count : 0;

    public void SetKind(GrassKind kind)
    {
        if (_kinds.TryGetValue(kind.Archetype, out var known) && known == kind)
            return;
        _kinds[kind.Archetype] = kind;
        Revision++;
        // Painted tufts of that kind are drawn with its new settings.
        foreach (var (file, changes) in _files)
        {
            if (changes.Added.Values.Any(t => t.Archetype == kind.Archetype))
                _fileRevisions[file] = Revision;
        }
    }

    public void Add(string file, IEnumerable<GrassTuft> tufts)
    {
        var changes = For(file);
        foreach (var tuft in tufts)
            changes.Added[tuft.Id] = tuft;
        Changed(file);
    }

    public void RemoveAdded(string file, IEnumerable<long> ids)
    {
        if (!_files.TryGetValue(file, out var changes))
            return;
        foreach (long id in ids)
            changes.Added.Remove(id);
        Changed(file);
    }

    public void RemoveOriginals(string file, IEnumerable<long> references)
    {
        For(file).Removed.UnionWith(references);
        Changed(file);
    }

    public void RestoreOriginals(string file, IEnumerable<long> references)
    {
        if (!_files.TryGetValue(file, out var changes))
            return;
        changes.Removed.ExceptWith(references);
        Changed(file);
    }

    private FileChanges For(string file)
    {
        if (!_files.TryGetValue(file, out var changes))
            _files[file] = changes = new FileChanges();
        return changes;
    }

    private void Changed(string file)
    {
        if (_files.TryGetValue(file, out var changes) && changes.Added.Count == 0 && changes.Removed.Count == 0)
            _files.Remove(file);
        Revision++;
        _fileRevisions[file] = Revision;
    }

    // The batches of a file with its changes: the game's batches without the tufts taken away (emptied ones left out),
    // then the painted tufts, by model, in batches over squares of BatchCell metres.
    public List<GrassBatch> Apply(string file, IReadOnlyList<GrassBatch> original)
    {
        if (!_files.TryGetValue(file, out var changes))
            return [.. original];
        var batches = new List<GrassBatch>(original.Count + 4);
        for (int b = 0; b < original.Count; b++)
        {
            var batch = original[b];
            if (changes.Removed.Count == 0)
            {
                batches.Add(batch);
                continue;
            }
            var kept = new byte[batch.Instances.Length];
            int count = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                if (changes.Removed.Contains(Ref(b, i)))
                    continue;
                batch.Instances.AsSpan(i * GrassBatch.InstanceSize, GrassBatch.InstanceSize).CopyTo(kept.AsSpan(count * GrassBatch.InstanceSize));
                count++;
            }
            if (count == batch.Count)
                batches.Add(batch);
            else if (count > 0)
                batches.Add(With(batch, kept[..(count * GrassBatch.InstanceSize)]));
        }
        foreach (var group in changes.Added.Values.OrderBy(t => t.Id)
            .GroupBy(t => (t.Archetype, X: (int)MathF.Floor(t.Position.X / BatchCell), Y: (int)MathF.Floor(t.Position.Y / BatchCell))))
        {
            var kind = _kinds.GetValueOrDefault(group.Key.Archetype) ?? DefaultKind(group.Key.Archetype);
            foreach (var chunk in group.Chunk(MaxBatchTufts))
                batches.Add(Build(kind, chunk));
        }
        return batches;
    }

    private static GrassKind DefaultKind(uint archetype) => new(archetype, new Vector3(0.6f, 1.2f, 0.1f), 60f, 30f, 0.5f, 1f);

    private static GrassBatch With(GrassBatch batch, byte[] instances) => new()
    {
        ArchetypeHash = batch.ArchetypeHash,
        Min = batch.Min,
        Max = batch.Max,
        ScaleRange = batch.ScaleRange,
        LodDistance = batch.LodDistance,
        FadeStart = batch.FadeStart,
        InstanceFadeRange = batch.InstanceFadeRange,
        OrientToTerrain = batch.OrientToTerrain,
        Instances = instances,
    };

    // A batch holding these tufts: its box fits them (at least 10 cm wide), each stored as the game stores tufts.
    private static GrassBatch Build(GrassKind kind, GrassTuft[] tufts)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var t in tufts)
        {
            min = Vector3.Min(min, t.Position);
            max = Vector3.Max(max, t.Position);
        }
        var centre = (min + max) * 0.5f;
        var half = Vector3.Max((max - min) * 0.5f, new Vector3(0.05f));
        min = centre - half;
        max = centre + half;
        var size = max - min;
        var instances = new byte[tufts.Length * GrassBatch.InstanceSize];
        for (int i = 0; i < tufts.Length; i++)
        {
            var t = tufts[i];
            var span = instances.AsSpan(i * GrassBatch.InstanceSize, GrassBatch.InstanceSize);
            var fraction = Vector3.Clamp((t.Position - min) / size, Vector3.Zero, Vector3.One) * 65535f;
            BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)MathF.Round(fraction.X));
            BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)MathF.Round(fraction.Y));
            BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)MathF.Round(fraction.Z));
            span[6] = t.SlopeX;
            span[7] = t.SlopeY;
            span[8] = t.Red;
            span[9] = t.Green;
            span[10] = t.Blue;
            span[11] = t.Scale;
            span[12] = 255; // Not darkened by occlusion.
        }
        return new GrassBatch
        {
            ArchetypeHash = kind.Archetype,
            Min = min,
            Max = max,
            ScaleRange = kind.ScaleRange,
            LodDistance = kind.LodDistance,
            FadeStart = kind.FadeStart,
            InstanceFadeRange = kind.InstanceFadeRange,
            OrientToTerrain = kind.OrientToTerrain,
            Instances = instances,
        };
    }

    // ---- herbe.json ----

    private const int TuftBytes = 8 + 4 + 12 + 6;

    private sealed record SavedKind(uint Archetype, float MinScale, float MaxScale, float RandomScale, float LodDistance, float FadeStart,
        float FadeRange, float Orient);

    private sealed record SavedFile(string File, List<long>? Removed, string? Added);

    private sealed record SavedEdits(int Format, List<SavedKind>? Kinds, List<SavedFile>? Files);

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format,
        _kinds.Values.OrderBy(k => k.Archetype).Select(k => new SavedKind(k.Archetype, k.ScaleRange.X, k.ScaleRange.Y, k.ScaleRange.Z,
            k.LodDistance, k.FadeStart, k.InstanceFadeRange, k.OrientToTerrain)).ToList(),
        _files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => new SavedFile(f.Key,
            f.Value.Removed.Count == 0 ? null : f.Value.Removed.Order().ToList(),
            f.Value.Added.Count == 0 ? null : Convert.ToBase64String(Pack(f.Value.Added.Values.OrderBy(t => t.Id))))).ToList()),
        new JsonSerializerOptions { WriteIndented = true });

    public static GrassEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new GrassEdits();
        foreach (var k in saved.Kinds ?? [])
            edits._kinds[k.Archetype] = new GrassKind(k.Archetype, new Vector3(k.MinScale, k.MaxScale, k.RandomScale), k.LodDistance,
                k.FadeStart, k.FadeRange, k.Orient);
        foreach (var f in saved.Files ?? [])
        {
            var changes = edits.For(f.File ?? ProjectFile);
            changes.Removed.UnionWith(f.Removed ?? []);
            foreach (var tuft in Unpack(f.Added is null ? [] : Convert.FromBase64String(f.Added)))
                changes.Added[tuft.Id] = tuft;
            if (changes.Added.Count == 0 && changes.Removed.Count == 0)
                edits._files.Remove(f.File ?? ProjectFile);
        }
        return edits;
    }

    public static byte[] Pack(IEnumerable<GrassTuft> tufts)
    {
        var list = tufts.ToList();
        var bytes = new byte[list.Count * TuftBytes];
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var span = bytes.AsSpan(i * TuftBytes, TuftBytes);
            BinaryPrimitives.WriteInt64LittleEndian(span, t.Id);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], t.Archetype);
            BinaryPrimitives.WriteSingleLittleEndian(span[12..], t.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(span[16..], t.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(span[20..], t.Position.Z);
            span[24] = t.SlopeX;
            span[25] = t.SlopeY;
            span[26] = t.Red;
            span[27] = t.Green;
            span[28] = t.Blue;
            span[29] = t.Scale;
        }
        return bytes;
    }

    public static List<GrassTuft> Unpack(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % TuftBytes != 0)
            throw new InvalidDataException($"{FileName} : touffes illisibles.");
        var tufts = new List<GrassTuft>(bytes.Length / TuftBytes);
        for (int o = 0; o < bytes.Length; o += TuftBytes)
        {
            var span = bytes.Slice(o, TuftBytes);
            tufts.Add(new GrassTuft(BinaryPrimitives.ReadInt64LittleEndian(span), BinaryPrimitives.ReadUInt32LittleEndian(span[8..]),
                new Vector3(BinaryPrimitives.ReadSingleLittleEndian(span[12..]), BinaryPrimitives.ReadSingleLittleEndian(span[16..]),
                    BinaryPrimitives.ReadSingleLittleEndian(span[20..])),
                span[24], span[25], span[26], span[27], span[28], span[29]));
        }
        return tufts;
    }
}
