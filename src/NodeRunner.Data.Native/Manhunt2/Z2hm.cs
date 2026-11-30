using System.Buffers.Binary;
using System.IO.Compression;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Data.Native.Manhunt2;

// Manhunt 2's compressed files: "Z2HM", the size once decompressed (32 bits), then a zlib stream.
public static class Z2hm
{
    private const uint Magic = 0x4D48325A; // "Z2HM"

    public const int HeaderSize = 8;

    public static bool IsCompressed(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic;

    // Size once decompressed, read from the header alone.
    public static long? SizeOf(ReadOnlySpan<byte> header) =>
        IsCompressed(header) ? BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) : null;

    // The file as the game reads it: decompressed when it is compressed, otherwise as is.
    public static byte[] Decompress(byte[] data, string what)
    {
        if (!IsCompressed(data))
            return data;
        long size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        ReadLimits.Check(size, ReadLimits.ArchivedFile, what);
        using var input = new ZLibStream(new MemoryStream(data, HeaderSize, data.Length - HeaderSize, writable: false), CompressionMode.Decompress);
        var output = new byte[size];
        int read = 0;
        while (read < output.Length)
        {
            int n = input.Read(output, read, output.Length - read);
            if (n == 0)
                throw new InvalidDataException($"{what} : fichier compressé incomplet ({read} octets sur {size}).");
            read += n;
        }
        if (input.ReadByte() >= 0)
            throw new InvalidDataException($"{what} : plus de données que la taille annoncée ({size} octets).");
        return output;
    }
}
