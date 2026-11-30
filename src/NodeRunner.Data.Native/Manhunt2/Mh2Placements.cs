using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace NodeRunner.Data.Native.Manhunt2;

// An object placed in a level (entity_pc.inst): its record (the kind of object, described by the .glg files), its own
// name, where it stands (Z up, like NodeRunner) and how it is turned.
public sealed record Mh2Placement(string Record, string Name, Vector3 Position, Quaternion Rotation, string Class);

// A kind of object from the .glg files ("RECORD name ... END"): its class, model and settings without a value
// (TRANSPARENT, ADDITIVEBLEND...).
public sealed record Mh2Record(string Name, string? Class, string? Model, IReadOnlySet<string> Flags);

public static class Mh2Placements
{
    // entity_pc.inst: a count, the size of each record, then the records: record name, own name (strings ending with
    // a zero, padded to 4 bytes), position, rotation (x, y, z, w), class name and settings when there are any.
    public static List<Mh2Placement> Read(byte[] data, string path)
    {
        int U32(int o) => o >= 0 && o + 4 <= data.Length ? (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o))
            : throw new InvalidDataException($"{path} : fichier tronqué.");
        float F32(int o) => BitConverter.Int32BitsToSingle(U32(o));
        int count = U32(0);
        if (count < 0 || (long)count * 4 + 4 > data.Length)
            throw new InvalidDataException($"{path} : nombre d'objets illisible.");
        var placements = new List<Mh2Placement>(count);
        int start = 4 + count * 4;
        for (int i = 0; i < count; i++)
        {
            int size = U32(4 + i * 4);
            if (size < 0 || (long)start + size > data.Length)
                throw new InvalidDataException($"{path} : objet {i} hors du fichier.");
            int at = start;
            string record = Text(data, ref at, start + size, path);
            string name = Text(data, ref at, start + size, path);
            var position = new Vector3(F32(at), F32(at + 4), F32(at + 8));
            var rotation = new Quaternion(F32(at + 12), F32(at + 16), F32(at + 20), F32(at + 24));
            at += 28;
            // Some records stop there (mirrors).
            string kind = at < start + size ? Text(data, ref at, start + size, path) : "";
            placements.Add(new Mh2Placement(record, name, position, rotation, kind));
            start += size;
        }
        return placements;
    }

    // The records of .glg files (text once decompressed); a later file overrides an earlier one for a name.
    public static Dictionary<string, Mh2Record> ReadRecords(IEnumerable<byte[]> files)
    {
        var records = new Dictionary<string, Mh2Record>(StringComparer.OrdinalIgnoreCase);
        foreach (var data in files)
        {
            string? name = null, kind = null, model = null;
            var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in Encoding.Latin1.GetString(data).Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                var words = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                string key = words[0];
                string? value = words.Length > 1 ? words[1].Trim() : null;
                if (key.Equals("RECORD", StringComparison.OrdinalIgnoreCase))
                {
                    name = value;
                    kind = model = null;
                    flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                else if (key.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    if (name is not null)
                        records[name] = new Mh2Record(name, kind, model, flags);
                    name = null;
                }
                else if (name is null)
                    continue;
                else if (key.Equals("CLASS", StringComparison.OrdinalIgnoreCase))
                    kind = value;
                else if (key.Equals("MODEL", StringComparison.OrdinalIgnoreCase))
                    model = value;
                else if (value is null)
                    flags.Add(key);
            }
        }
        return records;
    }

    private static string Text(byte[] data, ref int at, int end, string path)
    {
        int zero = Array.IndexOf(data, (byte)0, at, Math.Max(0, end - at));
        if (zero < 0)
            throw new InvalidDataException($"{path} : nom d'objet sans fin.");
        string text = Encoding.Latin1.GetString(data, at, zero - at);
        at = (zero + 4) & ~3;
        return text;
    }
}
