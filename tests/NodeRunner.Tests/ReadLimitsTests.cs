using System.Buffers.Binary;
using System.IO.Compression;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Native.Resources;
using NodeRunner.Data.Native.Textures;
using NodeRunner.Data.Textures;

namespace NodeRunner.Tests;

// Files larger than their limit, or announcing sizes they do not hold, are refused before they cost much.
public class ReadLimitsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nr_limits_" + Guid.NewGuid().ToString("N"));

    public ReadLimitsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Deflate(byte[] content)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(content);
        return output.ToArray();
    }

    [Fact]
    public void AFileOverItsLimitIsRefusedAndNamed()
    {
        var ex = Assert.Throws<InvalidDataException>(() => ReadLimits.ReadAll(new MemoryStream(new byte[1001]), 1000, "a.ydr"));
        Assert.Equal(1000, ReadLimits.LimitOf(ex));
        Assert.False(ReadLimits.IsBudgetSpent(ex));
        Assert.Equal(1000, ReadLimits.ReadAll(new MemoryStream(new byte[1000]), 1000, "a.ydr").Length);
        Assert.Throws<InvalidDataException>(() => ReadLimits.Check(-1, 1000, "a.ydr"));
    }

    [Fact]
    public void TheSharedBudgetCountsEveryFile()
    {
        var budget = new ReadBudget(100);
        ReadLimits.ReadAll(new MemoryStream(new byte[60]), 1000, "a", budget: budget);
        var ex = Assert.Throws<InvalidDataException>(() => ReadLimits.ReadAll(new MemoryStream(new byte[60]), 1000, "b", budget: budget));
        Assert.True(ReadLimits.IsBudgetSpent(ex));
        Assert.Null(ReadLimits.LimitOf(ex));
    }

    [Fact]
    public void ReadingStopsWhenCancelled()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => ReadLimits.ReadAll(new MemoryStream(new byte[10]), 1000, "a", cancel: cancel.Token));
    }

    [Fact]
    public void ACompressedFileThatGrowsPastItsLimitIsRefused()
    {
        // 4 MB of zeros stored in a few kilobytes: the flags (expected length) say nothing about it.
        var stored = Deflate(new byte[4 << 20]);
        var ex = Assert.Throws<InvalidDataException>(() => ResourceFile.Inflate(stored, 16, 1 << 20));
        Assert.Equal(1 << 20, ReadLimits.LimitOf(ex));
        Assert.Equal(4 << 20, ResourceFile.Inflate(stored, int.MaxValue).Length);
    }

    private static uint Crc(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    // A PNG made of its header only: the pixels it announces are never decoded.
    private string HugePng(int width, int height)
    {
        var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            png.Write(length);
            byte[] typed = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            png.Write(typed);
            Span<byte> crc = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(typed));
            png.Write(crc);
        }
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // bits per channel
        header[9] = 6;  // RGBA
        Chunk("IHDR", header);
        var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(new byte[width * 4 + 1]);
        Chunk("IDAT", idat.ToArray());
        Chunk("IEND", []);
        string path = Path.Combine(_folder, "huge.png");
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    [Fact]
    public void AnImageTooLargeForATextureIsRefusedBeforeItsPixelsAreDecoded()
    {
        string path = HugePng(9000, 9000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => TextureImport.Load(path));
        Assert.Contains("9000 x 9000", ex.Message);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64 << 20);

        var target = new StoredTexture("t", 4, 4, 1, TextureFormat.B8G8R8A8, 0, 64, false);
        Assert.Throws<InvalidDataException>(() => TextureImport.Convert(path, target));
    }
}
