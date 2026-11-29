using System.Text;
using NodeRunner.Data.Native.Compression;

namespace NodeRunner.Tests;

// Zstandard frames made by a reference encoder from generated text (no game data): every block and literal kind,
// tables predefined / compressed / repeated / RLE, checksums, several blocks.
public class ZstdTests
{
    private static readonly string[] Names = ["tiny", "single", "small", "medium", "blocks", "blocks19"];

    public static TheoryData<string> Frames()
    {
        var data = new TheoryData<string>();
        foreach (string name in Names)
            data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public void Decompress_ReferenceFrames_GiveTheOriginalBytes(string name)
    {
        var (frame, expected) = Vector(name);

        Assert.Equal(expected, Zstd.Decompress(frame, 1 << 20, "test"));
    }

    [Fact]
    public void Decompress_RawAndRepeatedBlocks()
    {
        byte[] frame =
        [
            0x28, 0xB5, 0x2F, 0xFD, 0x20, 8, // single segment, content size 8
            0x18, 0, 0, (byte)'a', (byte)'b', (byte)'c', // raw block of 3 bytes
            0x2B, 0, 0, (byte)'x', // last block: "x" repeated 5 times
        ];

        Assert.Equal("abcxxxxx", Encoding.ASCII.GetString(Zstd.Decompress(frame, 100, "test")));
    }

    [Fact]
    public void Decompress_SkipsSkippableFramesAndJoinsFrames()
    {
        var (small, smallText) = Vector("small");
        var (tiny, tinyText) = Vector("tiny");
        byte[] skippable = [0x53, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 1, 2, 3];
        byte[] input = [.. skippable, .. small, .. tiny, 0, 0, 0, 0, 0];

        Assert.Equal([.. smallText, .. tinyText], Zstd.Decompress(input, 1 << 20, "test"));
    }

    [Fact]
    public void Decompress_WrongChecksum_IsRefused()
    {
        var (frame, _) = Vector("small");
        frame[^1] ^= 1;

        Assert.Throws<InvalidDataException>(() => Zstd.Decompress(frame, 1 << 20, "test"));
    }

    [Fact]
    public void Decompress_TruncatedFrame_IsRefused()
    {
        var (frame, _) = Vector("medium");
        for (int length = 1; length < frame.Length; length += 7)
            Assert.Throws<InvalidDataException>(() => Zstd.Decompress(frame.AsSpan(0, length), 1 << 20, "test"));
    }

    [Fact]
    public void Decompress_LargerThanTheLimit_IsRefused()
    {
        var (frame, _) = Vector("blocks");

        Assert.Throws<InvalidDataException>(() => Zstd.Decompress(frame, 100_000, "test"));
    }

    // Damaged frames either decode or are refused: never another exception.
    [Fact]
    public void Decompress_DamagedFrames_OnlyFailCleanly()
    {
        uint seed = 12345;
        foreach (string name in Names)
        {
            var (original, _) = Vector(name);
            for (int i = 0; i < 300; i++)
            {
                byte[] frame = (byte[])original.Clone();
                for (int k = 0; k < 3; k++)
                {
                    seed = seed * 1664525 + 1013904223;
                    frame[4 + (int)(seed % (uint)(frame.Length - 4))] ^= (byte)(1 << (int)(seed >> 29));
                }
                try
                {
                    Zstd.Decompress(frame, 1 << 20, "test");
                }
                catch (InvalidDataException)
                {
                }
            }
        }
    }

    [Fact]
    public void XxHash64_OfNothing() => Assert.Equal(0xEF46DB3751D8E999, XxHash64.Hash([]));

    private static (byte[] Frame, byte[] Expected) Vector(string name) => name switch
    {
        "tiny" => (Convert.FromBase64String(Tiny), Sample(40, 1)),
        "single" => (Convert.FromBase64String(Single), Sample(220, 7)),
        "small" => (Convert.FromBase64String(Small), Sample(3000, 2)),
        "medium" => (Convert.FromBase64String(Medium), Sample(8000, 3)),
        "blocks" => (Convert.FromBase64String(Blocks), Repeated(300000, 4)),
        _ => (Convert.FromBase64String(Blocks19), Repeated(300000, 5)),
    };

    private static byte[] Sample(int size, uint seed)
    {
        string[] words = ["prop", "entity", "archetype", "lod", "x", "y", "z", "rotation", "flags", "0.000", "1.000", "map", "room",
            "portal"];
        var bytes = new List<byte>(size);
        uint s = seed;
        while (bytes.Count < size)
        {
            s = s * 1664525 + 1013904223;
            string word = (s >> 28) < 12 ? words[(s >> 16) % words.Length] : ((s >> 8) % 100000).ToString();
            foreach (char c in word)
                bytes.Add((byte)c);
            bytes.Add((byte)((s >> 4) % 7 == 0 ? '\n' : ' '));
        }
        return bytes.GetRange(0, size).ToArray();
    }

    // A sample repeated with one changed byte per copy: several blocks, mostly long matches.
    private static byte[] Repeated(int size, uint seed)
    {
        byte[] unit = Sample(5000, seed);
        var bytes = new byte[size];
        for (int i = 0; i < size; i++)
            bytes[i] = unit[i % unit.Length];
        for (int i = 0; i < size; i += 4999)
            bytes[i] ^= (byte)(i / 4999);
        return bytes;
    }

    private const string Tiny =
        "KLUv/SAoQQEAcm9vbQpmbGFncwp6IDAuMDAwIGZsYWdzIDEuMDAwCjk4MzY1IGZsYQ==";

    private const string Single =
        "KLUv/SDclQQAYkkcGpAlbQO7iIqsxYdF/9tPdydLInutW+rreivPT93rapIM5KT+rp2zkG3fzTynULp21Uv9eVLP2xsr2EEcMho+" +
        "Hy7DB2386IIh1utS9zrqwXJTdgMKyCBcofRU3byB2Gp1VlLyhGqMABAsdLOc5RAxQAILADAAE0hTjrU2GxjMXIf9wphbL+SPpgcB" +
        "VtF37gE=";

    private const string Small =
        "KLUv/WS4Ch0jANZ2exlwSwoPwxiFLcVE+o///34SrpCC16n632QBhQBuAGwAZENnseeSHManph6tui4TCeeCuGcigEA4rKeJlpaU" +
        "u1aHCxtap2edI5PMwvQWncRIOruxFmnS1qSj6qvFlQQEYsE1lT/EGCcQCwlTnRIeKV0IIBA8OGZOHBJcuDBDwQGBwEbDQYPCgA0h" +
        "G0Y4NCwgElZAHDQcGhALMpAwGgYMAhYOnhmACbKYhtbUycJIX5177gYNsVFLH0Xv73KIcUUlHy4yE/GZa7Smt5djvttyAqLw1et3" +
        "9M6q4pKVJXFI+BiR0bKOr99eVfpI7T69lzV/E5vb0dmubuV6FXMNW+lcLCmLdM1GjLMkMSrpd6nNS44lHfPhVJOnVC6041piDVaa" +
        "ns6EZ74k0s+UbyurOH2ac7Du4iZDOFf2/2jWv5ukpXr6h79Hv6r4GyX0aZAkpy6FZtZsmJ5YOVdVt4bkaqaNyvSQYIjSmvPymEqH" +
        "Nr+p2UKEaPFyc7ydFbKbk2mHr99Sl7QkhxSnOZ2dS9qWiSFEOOb5VokWHqXSadBUBBAIkvVfsSZ9CK5WImqpufBho7Dl69C7rp2H" +
        "kla0nrl6aJO5RqlnSkt+1uAWqkiVnV3eRtXYjXf6vGh9jP1sSA6i0lQfNnO0YXZTZRUi2RpiLQWBIqixGTLIoRGRkSRJayEECQOi" +
        "QKY+EaA06RzD0mQYAxoEwCp8g+T+oKW2WHVIcjI2/klH7WiWRJoo2LinabwkWRgoUjqH+AImnhdFcHUha1aplXsG0RwBsV96Ef4/" +
        "MXGOwSHZh5ypjRMvnMcSni7mZYCrfHsZZImxa0qRqMCiXkNpSaIPHsUnCa/7YR5TQzh04xoSFFjgLoXsu8MrHDTT9N8AlATMWHIe" +
        "yLiLpGthsQpIzfEM3f4+fm4ABanjceTDxYUzMH81RZ4oYewP3v0gab6kAgQcodptn9Ex4J8PvT3x4Q+sCgiq1Ij/7NItN6ZYH/Y2" +
        "cR5aVyEOUnu50oDv+Xk1IBp6AbyXirWbq6gxyAjN31RheE82tDgs28Ek2xyCUQ5os3mpLzUolIvyEmlIyEK2BPLBRmhMVmdTrhTm" +
        "iIcBsc7tpt9xPb5vitLCkChYlfLltzuyAkMwpTroFzWiAhamljSMfAtkYrILaNKUgzj3kTvD8vOSa5LdbBEUFj+eqz4rkLcv51zK" +
        "e0VOhtk3E21kTsIHz42R4P6JCHOlPw80cwjv/Ut2X+MhESMGbI/HonQPyg3PrWcWhLe6um+WYJICT1zZ9kor8jKVsIsQp4BKwGMt" +
        "+0gwUih3L617I9MQT3kVuTuQFVFVbq2L7XcSnmhbucTaRm2CId6AxMmijZbjgfBwCECxReV4H2TpFJR5yNtwNFC/Gw7489BaSnv9" +
        "BsBKkBu0K0FbxswyyMUo0taCpVK1887Y6yoRsInp8IIFlLMDXaDR7dVIVsM3/3Q9g2IYSBHT8e6FRwDkrqBjTJbHAFb5wOppOmwE" +
        "AzFlh1oBsCpt1Fs3";

    private const string Medium =
        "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" +
        "76hZ";

    private const string Blocks =
        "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";

    private const string Blocks19 =
        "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";
}
