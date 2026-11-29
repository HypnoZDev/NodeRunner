using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Native.Compression;
using NodeRunner.Data.Native.Gta4;

namespace NodeRunner.Data.Native.Rdr;

public enum RdrStorage
{
    Stored,
    Compressed,
    Resource,
}

// A file of a Red Dead Redemption archive. Stored: kept as is; Compressed: zstd (or, for older files, deflate) data
// giving Size bytes; Resource: an "RSC" header then zstd or zlib data, Size being its memory pages once decompressed.
public readonly record struct RdrEntry(string Name, int Disk, long Offset, int StoredSize, RdrStorage Storage, long Size,
    int ResourceVersion, uint ResourceFlags, uint ExtendedFlags);

// Red Dead Redemption archive (".rpf" version 6, big-endian): a 16-byte header (magic, entry count, offset of the names
// / 8, encryption tag), then 20-byte entries (name hash, stored size, offset, flags, extended flags). A folder gives its
// first child and its child count; a file its offset / 8, a resource keeping its version in the low byte. The names come
// last: an (offset, date) pair per entry, then the strings. The table and the names are encrypted in whole 16-byte
// blocks.
public static class Rpf6Archive
{
    public const uint Magic = 0x52504636;
    private const int HeaderSize = 16;
    private const int EntrySize = 20;
    private const int MaxEntries = 1 << 20;
    private const long MaxNamesSize = 64L << 20;
    private const uint FolderFlag = 0x80000000;
    private const uint ResourceFlag = 0x80000000;
    private const uint CompressedFlag = 0x40000000;
    private const uint ResourceMagic = 0x00435352; // "RSC", the 4th byte being 0x05 or 0x85
    private const byte ExtendedHeader = 0x85;

    public static bool IsEncrypted(SafeFileHandle handle)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        return RandomAccess.Read(handle, header, 0) == HeaderSize && BinaryPrimitives.ReadUInt32BigEndian(header) == Magic
            && BinaryPrimitives.ReadUInt32BigEndian(header[12..]) != 0;
    }

    public static List<RdrEntry> Read(SafeFileHandle handle, int disk, Gta4Cipher? cipher)
    {
        long length = RandomAccess.GetLength(handle);
        var header = new byte[HeaderSize];
        ImgArchive.ReadExactly(handle, header, 0);
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != Magic)
            throw new InvalidDataException("pas une archive .rpf de Red Dead Redemption (version 6)");
        uint count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        long namesOffset = (long)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) * 8;
        bool encrypted = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12)) != 0;
        if (encrypted && cipher is null)
            throw new InvalidDataException("archive chiffrée, clé du jeu introuvable");
        long tableSize = count * (long)EntrySize;
        if (encrypted)
            tableSize = (tableSize + 15) & ~15L;
        if (count == 0 || count > MaxEntries || HeaderSize + tableSize > length)
            throw new InvalidDataException("table des fichiers invalide");

        var table = new byte[tableSize];
        ImgArchive.ReadExactly(handle, table, HeaderSize);
        if (encrypted)
            cipher!.Decrypt(table);
        string?[] names = ReadNames(handle, length, namesOffset, (int)count, encrypted ? cipher : null);

        if ((Field(table, 0, 2) & FolderFlag) == 0)
            throw new InvalidDataException("table des fichiers invalide");
        var entries = new List<RdrEntry>((int)count);
        var paths = new string[count];
        var visited = new bool[count];
        visited[0] = true;
        paths[0] = "";
        var folders = new Queue<int>();
        folders.Enqueue(0);
        while (folders.TryDequeue(out int folder))
        {
            uint first = Field(table, folder, 2) & ~FolderFlag;
            uint children = Field(table, folder, 3);
            if (first >= count || children > count - first)
                throw new InvalidDataException("table des fichiers invalide");
            for (int child = (int)first; child < first + children; child++)
            {
                if (visited[child])
                    continue;
                visited[child] = true;
                string name = ValidName(names[child]) ?? $"0x{Field(table, child, 0):X8}";
                string path = paths[folder].Length == 0 ? name : paths[folder] + Path.DirectorySeparatorChar + name;
                uint offsetField = Field(table, child, 2);
                if ((offsetField & FolderFlag) != 0)
                {
                    paths[child] = path;
                    folders.Enqueue(child);
                    continue;
                }
                if (FileEntry(table, child, path, disk) is { } entry && entry.Offset + entry.StoredSize <= length)
                    entries.Add(entry);
            }
        }
        return entries;
    }

    private static RdrEntry? FileEntry(byte[] table, int index, string path, int disk)
    {
        uint storedSize = Field(table, index, 1);
        uint offsetField = Field(table, index, 2);
        uint flags = Field(table, index, 3);
        uint extended = Field(table, index, 4);
        if (storedSize > int.MaxValue)
            return null;
        if ((flags & ResourceFlag) != 0)
        {
            var (system, graphics) = ResourceSizes(flags, extended);
            return new RdrEntry(path, disk, (long)(offsetField & 0x7FFFFF00) * 8, (int)storedSize, RdrStorage.Resource,
                system + graphics, (int)(offsetField & 0xFF), flags, extended);
        }
        bool compressed = (flags & CompressedFlag) != 0;
        return new RdrEntry(path, disk, (long)offsetField * 8, (int)storedSize,
            compressed ? RdrStorage.Compressed : RdrStorage.Stored, compressed ? flags & 0x3FFFFFFF : storedSize, 0, 0, 0);
    }

    // Size of the memory pages of a resource: extended flags (header "RSC\x85") count 4 KB pages, otherwise the flags
    // are those of GTA IV resources.
    public static (long System, long Graphics) ResourceSizes(uint flags, uint extended)
    {
        if (extended != 0)
            return ((long)(extended & 0x3FFF) << 12, (long)((extended >> 14) & 0x3FFF) << 12);
        var (system, graphics) = ImgArchive.ResourceSizes(flags);
        return (system, graphics);
    }

    // Content of a resource as stored in the archive (header included), decompressed, with the size of its system
    // pages (the graphics pages follow them).
    public static (byte[] Data, int SystemSize) InflateResource(ReadOnlySpan<byte> stored)
    {
        if (stored.Length < 12 || (BinaryPrimitives.ReadUInt32LittleEndian(stored) & 0x00FFFFFF) != ResourceMagic
            || stored[3] is not (0x05 or ExtendedHeader))
            throw new InvalidDataException("ressource invalide");
        bool extendedHeader = stored[3] == ExtendedHeader;
        int headerSize = extendedHeader ? 16 : 12;
        if (stored.Length < headerSize)
            throw new InvalidDataException("ressource invalide");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(stored[8..]);
        uint extended = extendedHeader ? BinaryPrimitives.ReadUInt32LittleEndian(stored[12..]) : 0;
        var (system, graphics) = ResourceSizes(flags, extended);
        var payload = stored[headerSize..];
        byte[] data;
        if (Zstd.IsFrame(payload))
            data = Zstd.Decompress(payload, ReadLimits.ArchivedFile, "ressource", system + graphics);
        else if (IsZlib(payload))
            data = Unpack(payload, zlib: true, system + graphics, "ressource");
        else
            throw new InvalidDataException("ressource chiffrée ou compressée d'une façon inconnue");
        return (data, (int)Math.Min(system, data.Length));
    }

    // Content of a compressed file (not a resource).
    public static byte[] Inflate(ReadOnlySpan<byte> stored, long size) =>
        Zstd.IsFrame(stored)
            ? Zstd.Decompress(stored, ReadLimits.ArchivedFile, "fichier", size)
            : Unpack(stored, zlib: false, size, "fichier");

    private static byte[] Unpack(ReadOnlySpan<byte> data, bool zlib, long size, string what)
    {
        try
        {
            using var input = new MemoryStream(data.ToArray());
            using Stream stream = zlib
                ? new ZLibStream(input, CompressionMode.Decompress)
                : new DeflateStream(input, CompressionMode.Decompress);
            return ReadLimits.ReadAll(stream, ReadLimits.ArchivedFile, what, size);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException($"{what} : données compressées invalides", ex);
        }
    }

    private static bool IsZlib(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && (data[0] & 0x0F) == 8 && ((data[0] << 8) | data[1]) % 31 == 0;

    private static string?[] ReadNames(SafeFileHandle handle, long length, long offset, int count, Gta4Cipher? cipher)
    {
        var names = new string?[count];
        if (offset <= 0 || offset >= length)
            return names;
        long size = Math.Min(length - offset, MaxNamesSize);
        if (size < count * 8L)
            return names;
        var data = new byte[size];
        ImgArchive.ReadExactly(handle, data, offset);
        cipher?.Decrypt(data);
        long strings = count * 8L;
        for (int i = 0; i < count; i++)
        {
            long start = strings + BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i * 8));
            if (start >= size)
                continue;
            int end = Array.IndexOf(data, (byte)0, (int)start);
            if (end < 0)
                end = (int)size;
            names[i] = Encoding.ASCII.GetString(data, (int)start, end - (int)start);
        }
        return names;
    }

    // A name usable as one path component.
    private static string? ValidName(string? name) =>
        string.IsNullOrEmpty(name) || name is "." or ".." || name.Length > 255
            || name.AsSpan().IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl)
            ? null
            : name;

    private static uint Field(byte[] table, int entry, int field) =>
        BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(entry * EntrySize + field * 4));
}
