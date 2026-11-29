using NodeRunner.Data.Hashing;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Native.Gta4;

// Where a texture keeps its fields. GTA IV: name at 0x14, width / height (ushort) at 0x1C / 0x1E, D3D9 format at 0x20,
// mip levels (byte) at 0x27, pixel data at 0x48. Red Dead Redemption stores the size of the pixel data at 0x14, which
// moves the other fields by 4 bytes.
public sealed record TextureFields(int Name, int Width, int Height, int Format, int Levels, int Data)
{
    public static readonly TextureFields Gta4 = new(0x14, 0x1C, 0x1E, 0x20, 0x27, 0x48);

    public static readonly TextureFields Rdr = new(0x18, 0x20, 0x22, 0x24, 0x2B, 0x4C);
}

// Reads GTA IV and Red Dead Redemption textures: ".wtd" dictionaries and the dictionaries embedded in models (same
// layout). Texture names are stored as "pack:/name.dds"; the dictionary keys and the model references use the bare name.
public static class Gta4Textures
{
    // Dictionary: hashes at 0x10, textures at 0x18 (pointer arrays).
    private const int DictionaryHashes = 0x10, DictionaryItems = 0x18;
    // D3D9 formats converted on reading.
    private const uint A4R4G4B4 = 26;

    public static Dictionary<uint, TextureData> ReadDictionary(Gta4Drawables.Resource res, int dictionary,
        TextureFields? fields = null)
    {
        fields ??= TextureFields.Gta4;
        var textures = new Dictionary<uint, TextureData>();
        if (dictionary < 0)
            return textures;
        int hashes = res.Pointer(dictionary + DictionaryHashes);
        int i = 0;
        foreach (int texture in res.Pointers(dictionary + DictionaryItems))
        {
            uint hash = res.UInt(hashes + i++ * 4);
            if (ReadTexture(res, texture, fields) is { } data)
                textures[hash != 0 ? hash : data.NameHash] = data;
        }
        return textures;
    }

    public static string BareName(string name)
    {
        int slash = name.LastIndexOfAny([':', '/', '\\']);
        if (slash >= 0)
            name = name[(slash + 1)..];
        return name.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static TextureData? ReadTexture(Gta4Drawables.Resource res, int texture, TextureFields fields)
    {
        if (texture < 0)
            return null;
        uint d3d = res.UInt(texture + fields.Format);
        bool converted = d3d == A4R4G4B4;
        var format = converted ? TextureFormat.B8G8R8A8 : Format(d3d);
        int width = res.UShort(texture + fields.Width);
        int height = res.UShort(texture + fields.Height);
        int levels = Math.Max(1, (int)res.Data[Math.Min(texture + fields.Levels, res.Data.Length - 1)]);
        int data = res.Pointer(texture + fields.Data);
        if (format == TextureFormat.Unknown || width == 0 || height == 0 || data < 0)
            return null;

        // Keep the levels that fit in the file.
        int size = 0, kept = 0;
        for (; kept < levels; kept++)
        {
            int slice = TextureLayout.Pitch(format, width >> kept, height >> kept).SlicePitch;
            if (converted)
                slice /= 2;
            if ((long)data + size + slice > res.Data.Length)
                break;
            size += slice;
        }
        if (kept == 0)
            return null;

        string name = BareName(res.String(res.Pointer(texture + fields.Name)) ?? "");
        var pixels = res.Data.AsSpan(data, size);
        return new TextureData
        {
            NameHash = Joaat.Hash(name),
            Name = name,
            Width = width,
            Height = height,
            MipLevels = kept,
            Format = format,
            Data = converted ? ExpandA4R4G4B4(pixels) : pixels.ToArray(),
        };
    }

    // 16-bit pixels (alpha, red, green, blue on 4 bits each) as blue, green, red, alpha bytes.
    private static byte[] ExpandA4R4G4B4(ReadOnlySpan<byte> pixels)
    {
        var result = new byte[pixels.Length * 2];
        for (int i = 0; i + 1 < pixels.Length; i += 2)
        {
            int v = pixels[i] | pixels[i + 1] << 8;
            result[i * 2] = (byte)((v & 0xF) * 17);
            result[i * 2 + 1] = (byte)(((v >> 4) & 0xF) * 17);
            result[i * 2 + 2] = (byte)(((v >> 8) & 0xF) * 17);
            result[i * 2 + 3] = (byte)((v >> 12) * 17);
        }
        return result;
    }

    // D3D9 formats: four-character codes for the compressed ones, numbers otherwise.
    private static TextureFormat Format(uint d3d) => d3d switch
    {
        0x31545844 => TextureFormat.Bc1, // DXT1
        0x33545844 => TextureFormat.Bc2, // DXT3
        0x35545844 => TextureFormat.Bc3, // DXT5
        21 => TextureFormat.B8G8R8A8,
        22 => TextureFormat.B8G8R8X8,
        25 => TextureFormat.B5G5R5A1,
        28 => TextureFormat.A8,
        32 => TextureFormat.R8G8B8A8, // A8B8G8R8: red first in memory
        50 => TextureFormat.L8,
        _ => TextureFormat.Unknown,
    };
}

// Texture dictionaries (".wtd") of a GTA IV installation.
public sealed class Gta4TextureReader(Gta4FileSystem files) : ITextureReader
{
    public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path)
    {
        if (files.ReadResource(path) is not { } resource)
            return new Dictionary<uint, TextureData>();
        try
        {
            return Gta4Textures.ReadDictionary(new Gta4Drawables.Resource(resource.Data, resource.SystemSize), 0);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException($"{path} : textures illisibles ({ex.Message})", ex);
        }
    }
}
