using System.Buffers.Binary;
using NodeRunner.Data.Native.Textures;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Native.Manhunt2;

// Manhunt 2's texture files (.tex, "TDCT" once decompressed): a circular list of textures whose head sits at 0x24, each
// one holding a whole .dds image. Offsets are from the start of the file.
public sealed class Mh2TextureReader(Mh2FileSystem files) : ITextureReader
{
    private const uint Magic = 0x54444354; // "TCDT"
    private const int ListHead = 0x24;
    private const int NameOffset = 0x08, NameLength = 0x40, DdsOffset = 0x60, DdsSize = 0x68, NodeSize = 0x6C;

    // A file can hold two textures of the same name: the first one is kept.
    public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path)
    {
        var textures = new Dictionary<uint, TextureData>();
        if (files.ReadFile(path) is { } data)
            foreach (var texture in Read(data, path))
                textures.TryAdd(texture.NameHash, texture);
        return textures;
    }

    public static bool IsTextureFile(ReadOnlySpan<byte> data) =>
        data.Length >= 0x2C && BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic;

    // Every texture of the file, in its order; a texture that cannot be read is left out (named in errors).
    public static List<TextureData> Read(byte[] data, string path, List<string>? errors = null)
    {
        if (!IsTextureFile(data))
            throw new InvalidDataException($"{path} : ce n'est pas un fichier de textures de Manhunt 2.");
        int U32(int o) => o >= 0 && o + 4 <= data.Length ? (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o))
            : throw new InvalidDataException($"{path} : fichier de textures tronqué.");
        int count = U32(0x20);
        var textures = new List<TextureData>(Math.Clamp(count, 0, 4096));
        var seen = new HashSet<int>();
        for (int node = U32(ListHead); node != ListHead; node = U32(node))
        {
            if (node < 0 || node + NodeSize > data.Length || !seen.Add(node) || seen.Count > count)
                throw new InvalidDataException($"{path} : liste de textures abîmée.");
            var nameBytes = data.AsSpan(node + NameOffset, NameLength);
            int end = nameBytes.IndexOf((byte)0);
            string name = System.Text.Encoding.Latin1.GetString(end < 0 ? nameBytes : nameBytes[..end]);
            int offset = U32(node + DdsOffset), size = U32(node + DdsSize);
            try
            {
                if (offset < 0 || size <= 0 || (long)offset + size > data.Length)
                    throw new InvalidDataException($"{name} : image hors du fichier.");
                textures.Add(DdsFile.Read(data.AsSpan(offset, size), name));
            }
            catch (InvalidDataException ex)
            {
                errors?.Add($"{path} : {ex.Message}");
            }
        }
        return textures;
    }
}
