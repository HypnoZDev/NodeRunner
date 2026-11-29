using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Native.Rdr;

namespace NodeRunner.Tests;

// Red Dead Redemption ".rpf" archives built in memory (no game file): folders, names, stored / compressed files,
// resources with both headers, encryption.
public class RdrArchiveTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "noderunner-rpf6-" + Guid.NewGuid().ToString("N"));
    private static readonly Gta4Cipher Key = new(Enumerable.Range(0, 32).Select(i => (byte)(i * 37 + 11)).ToArray());
    private static readonly Gta4Cipher WrongKey = new(Enumerable.Range(0, 32).Select(i => (byte)(i * 53 + 7)).ToArray());

    private static readonly byte[] Readme = Encoding.ASCII.GetBytes("stored as is");
    private static readonly byte[] Notes = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("compressed with zstd. ", 40)));
    private static readonly byte[] Audio = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("older deflate file. ", 30)));
    private static readonly byte[] Model = Enumerable.Range(0, 0x1000).Select(i => (byte)(i * 7)).ToArray();
    private static readonly byte[] Texture = Enumerable.Range(0, 0x2000).Select(i => (byte)(i / 3)).ToArray();

    public RdrArchiveTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Locator_TakesTheFolderWithTheGameAndItsArchives()
    {
        Assert.False(NodeRunner.Data.Installation.RdrInstallLocator.IsGameFolder(_folder));
        File.WriteAllBytes(Path.Combine(_folder, "RDR.exe"), []);
        Assert.Null(NodeRunner.Data.Installation.RdrInstallLocator.Resolve(_folder));
        Directory.CreateDirectory(Path.Combine(_folder, "game"));

        Assert.Equal(_folder, NodeRunner.Data.Installation.RdrInstallLocator.Resolve(_folder + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Read_EncryptedArchive_ListsFilesWithTheirKind()
    {
        string path = Path.Combine(_folder, "test.rpf");
        File.WriteAllBytes(path, BuildArchive(Key));
        using var handle = File.OpenHandle(path);

        Assert.True(Rpf6Archive.IsEncrypted(handle));
        var entries = Rpf6Archive.Read(handle, 0, Key).ToDictionary(e => e.Name);

        Assert.Equal(5, entries.Count);
        Assert.Equal(RdrStorage.Stored, entries[@"data\readme.txt"].Storage);
        Assert.Equal(RdrStorage.Compressed, entries[@"data\notes.txt"].Storage);
        Assert.Equal(Notes.Length, entries[@"data\notes.txt"].Size);
        Assert.Equal(RdrStorage.Compressed, entries[@"data\sub\audio.dat"].Storage);
        var model = entries[@"data\model.wvd"];
        Assert.Equal((RdrStorage.Resource, 0x85, 0x1000L), (model.Storage, model.ResourceVersion, model.Size));
        var texture = entries[@"data\sub\texture.wtd"];
        Assert.Equal((RdrStorage.Resource, 0x0A, 0x2000L), (texture.Storage, texture.ResourceVersion, texture.Size));
    }

    [Fact]
    public void Read_EncryptedArchive_NeedsTheRightKey()
    {
        string path = Path.Combine(_folder, "test.rpf");
        File.WriteAllBytes(path, BuildArchive(Key));
        using var handle = File.OpenHandle(path);

        Assert.Throws<InvalidDataException>(() => Rpf6Archive.Read(handle, 0, null));
        Assert.Throws<InvalidDataException>(() => Rpf6Archive.Read(handle, 0, WrongKey));
    }

    [Fact]
    public void Read_PlainArchive_NeedsNoKey()
    {
        string path = Path.Combine(_folder, "plain.rpf");
        File.WriteAllBytes(path, BuildArchive(null));
        using var handle = File.OpenHandle(path);

        Assert.False(Rpf6Archive.IsEncrypted(handle));
        Assert.Equal(5, Rpf6Archive.Read(handle, 0, null).Count);
    }

    [Fact]
    public void Read_FolderOutsideTheTable_IsRefused()
    {
        byte[] archive = BuildArchive(null);
        BinaryPrimitives.WriteUInt32BigEndian(archive.AsSpan(16 + 20 + 12), 1000); // child count of "data"
        string path = Path.Combine(_folder, "broken.rpf");
        File.WriteAllBytes(path, archive);
        using var handle = File.OpenHandle(path);

        Assert.Throws<InvalidDataException>(() => Rpf6Archive.Read(handle, 0, null));
    }

    [Fact]
    public void FileSystem_ReadsArchivesAndLooseFiles()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "game"));
        File.WriteAllBytes(Path.Combine(_folder, "game", "test.rpf"), BuildArchive(Key));
        File.WriteAllText(Path.Combine(_folder, "loose.txt"), "loose");
        using var files = new RdrFileSystem();

        files.Open(_folder, cipher: Key);

        Assert.Empty(files.Errors);
        Assert.Equal([@"game\test.rpf"], files.EnumerateArchives());
        string data = @"game\test.rpf\data\";
        Assert.Equal(Readme, files.ReadFile(data + "readme.txt"));
        Assert.Equal(Notes, files.ReadFile(data + "notes.txt"));
        Assert.Equal(Audio, files.ReadFile(data + @"sub\audio.dat"));
        Assert.Equal(Model, files.ReadFile(data + "model.wvd"));
        var texture = files.ReadResource(data + @"sub\texture.wtd");
        Assert.NotNull(texture);
        Assert.Equal(Texture, texture.Value.Data);
        Assert.Equal(0x1000, texture.Value.SystemSize);
        Assert.Null(files.ReadResource(data + "readme.txt"));
        Assert.Equal([data + "model.wvd"], files.EnumerateFiles("wvd"));
        Assert.Equal("loose"u8.ToArray(), files.ReadFile("loose.txt"));
        Assert.True(files.FileExists(data + "notes.txt"));
        Assert.False(files.FileExists(@"..\outside.txt"));
    }

    [Fact]
    public void FileSystem_EncryptedArchiveWithoutKey_IsReported()
    {
        File.WriteAllBytes(Path.Combine(_folder, "locked.rpf"), BuildArchive(Key));
        File.WriteAllBytes(Path.Combine(_folder, "RDR.exe"), new byte[4096]);
        using var files = new RdrFileSystem();

        files.Open(_folder);

        Assert.Empty(files.AllFiles);
        Assert.Contains(files.Errors, e => e.Contains("Clé des archives introuvable"));
        Assert.Contains(files.Errors, e => e.StartsWith("locked.rpf"));
    }

    [Fact]
    public void InflateResource_UnknownPayload_IsRefused()
    {
        byte[] resource = [.. ResourceHeader(0x05, 2, 0xC0000010, null), 1, 2, 3, 4, 5, 6, 7, 8];

        Assert.Throws<InvalidDataException>(() => Rpf6Archive.InflateResource(resource));
    }

    // root -> data -> readme.txt, notes.txt, model.wvd, sub -> audio.dat, texture.wtd
    private static byte[] BuildArchive(Gta4Cipher? cipher)
    {
        string[] names = ["", "data", "readme.txt", "notes.txt", "model.wvd", "sub", "audio.dat", "texture.wtd"];
        byte[][] contents =
        [
            [], [], Readme, ZstdFrame(Notes), [.. ResourceHeader(0x05, 0x85, 0xC0000010, null), .. ZstdFrame(Model)],
            [], Deflate(Audio, zlib: false), [.. ResourceHeader(0x85, 0x0A, 0x80000000, 0x80004001), .. Deflate(Texture, zlib: true)],
        ];
        int count = names.Length;
        int tableSize = (count * 20 + 15) & ~15;
        var data = new MemoryStream();
        data.Write(new byte[16 + tableSize]);
        var offsets = new long[count];
        for (int i = 0; i < count; i++)
        {
            if (contents[i].Length == 0)
                continue;
            data.SetLength((data.Length + 2047) & ~2047L);
            data.Position = data.Length;
            offsets[i] = data.Length;
            data.Write(contents[i]);
        }
        data.SetLength((data.Length + 7) & ~7L);
        data.Position = data.Length;
        long namesOffset = data.Length;

        var table = new byte[tableSize];
        void Set(int entry, uint hash, uint size, uint offset, uint flags, uint extended)
        {
            var e = table.AsSpan(entry * 20, 20);
            BinaryPrimitives.WriteUInt32BigEndian(e, hash);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], size);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], offset);
            BinaryPrimitives.WriteUInt32BigEndian(e[12..], flags);
            BinaryPrimitives.WriteUInt32BigEndian(e[16..], extended);
        }
        uint Plain(int i) => (uint)(offsets[i] / 8);
        uint Resource(int i, uint version) => (uint)(offsets[i] / 8) | version;
        Set(0, 0, 0, 0x80000001, 1, 0);
        Set(1, 1, 0, 0x80000002, 4, 0);
        Set(2, 2, (uint)contents[2].Length, Plain(2), (uint)Readme.Length, 0);
        Set(3, 3, (uint)contents[3].Length, Plain(3), 0x40000000 | (uint)Notes.Length, 0);
        Set(4, 4, (uint)contents[4].Length, Resource(4, 0x85), 0xC0000010, 0);
        Set(5, 5, 0, 0x80000006, 2, 0);
        Set(6, 6, (uint)contents[6].Length, Plain(6), 0x40000000 | (uint)Audio.Length, 0);
        Set(7, 7, (uint)contents[7].Length, Resource(7, 0x0A), 0x80000000, 0x80004001);

        var namesBlock = new MemoryStream();
        var strings = new MemoryStream();
        foreach (string name in names)
        {
            var pair = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(pair, (uint)strings.Length);
            namesBlock.Write(pair);
            strings.Write(Encoding.ASCII.GetBytes(name + "\0"));
        }
        strings.WriteTo(namesBlock);
        byte[] namesData = namesBlock.ToArray();

        var header = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(header, Rpf6Archive.Magic);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)count);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)(namesOffset / 8));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), cipher is null ? 0 : 0xFFFFFFFD);
        if (cipher is not null)
        {
            cipher.Encrypt(table);
            cipher.Encrypt(namesData);
        }
        data.Write(namesData);
        byte[] archive = data.ToArray();
        header.CopyTo(archive, 0);
        table.CopyTo(archive, 16);
        return archive;
    }

    private static byte[] ResourceHeader(byte kind, uint version, uint flags, uint? extended)
    {
        var header = new byte[extended is null ? 12 : 16];
        "RSC"u8.CopyTo(header);
        header[3] = kind;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), flags);
        if (extended is { } value)
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), value);
        return header;
    }

    // A zstd frame made of one raw block.
    private static byte[] ZstdFrame(byte[] content)
    {
        var frame = new List<byte> { 0x28, 0xB5, 0x2F, 0xFD, 0xA0 };
        frame.AddRange(BitConverter.GetBytes((uint)content.Length));
        int blockHeader = 1 | content.Length << 3;
        frame.AddRange([(byte)blockHeader, (byte)(blockHeader >> 8), (byte)(blockHeader >> 16)]);
        frame.AddRange(content);
        return [.. frame];
    }

    private static byte[] Deflate(byte[] content, bool zlib)
    {
        var output = new MemoryStream();
        using (Stream stream = zlib
            ? new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)
            : new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            stream.Write(content);
        return output.ToArray();
    }
}
