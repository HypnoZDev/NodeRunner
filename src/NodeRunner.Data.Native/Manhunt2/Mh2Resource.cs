using System.Buffers.Binary;
using System.Text;

namespace NodeRunner.Data.Native.Manhunt2;

// The layout shared by Manhunt 2's structured files (.mdl, .bsp, .tex once decompressed): a header (magic, 1, size,
// offset of the relocation table twice, number of entries), structures that point to each other by offsets from the
// start of the file, and at the end the relocation table: the place of every one of those pointers.
internal sealed class Mh2Resource
{
    private const int HeaderSize = 0x18;

    public byte[] Data { get; }

    public string Path { get; }

    public Mh2Resource(byte[] data, uint magic, string path)
    {
        Data = data;
        Path = path;
        if (data.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(data) != magic)
            throw new InvalidDataException($"{path} : ce n'est pas le bon genre de fichier.");
    }

    public int U32(int offset) => offset >= 0 && offset + 4 <= Data.Length
        ? (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset))
        : throw new InvalidDataException($"{Path} : fichier tronqué.");

    public ushort U16(int offset) => offset >= 0 && offset + 2 <= Data.Length
        ? BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(offset))
        : throw new InvalidDataException($"{Path} : fichier tronqué.");

    public float F32(int offset) => BitConverter.Int32BitsToSingle(U32(offset));

    public bool Holds(int offset, long length) => offset >= 0 && length >= 0 && offset + length <= Data.Length;

    // Every place a pointer leads to, without repeats, in file order.
    public SortedSet<int> PointerTargets()
    {
        int table = U32(0x0C), count = U32(0x14);
        if (count < 0 || !Holds(table, (long)count * 4))
            throw new InvalidDataException($"{Path} : table des pointeurs hors du fichier.");
        var targets = new SortedSet<int>();
        for (int i = 0; i < count; i++)
        {
            int place = U32(table + i * 4);
            if (Holds(place, 4))
                targets.Add(U32(place));
        }
        return targets;
    }

    // A null-terminated name at an offset; "" when the offset is outside the file.
    public string Name(int offset, int maxLength = 256)
    {
        if (!Holds(offset, 1))
            return "";
        var bytes = Data.AsSpan(offset, Math.Min(maxLength, Data.Length - offset));
        int end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
