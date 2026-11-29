using System.Buffers.Binary;
using System.Text;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Textures;

namespace NodeRunner.Tests;

// Red Dead Redemption texture dictionary built in memory (no game file): the texture fields sit 4 bytes further than
// in GTA IV, and 16-bit textures are widened to 32 bits.
public class RdrTextureTests
{
    private const uint Base = 0x50000000;

    [Fact]
    public void ReadDictionary_ReadsTheFieldsOfRedDeadRedemption()
    {
        var data = new byte[0x400];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void UShort(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
        void Text(int at, string value) => Encoding.ASCII.GetBytes(value + "\0").CopyTo(data, at);

        UInt(0x10, Base + 0x100);
        UShort(0x14, 3);
        UInt(0x18, Base + 0x110);
        UShort(0x1C, 3);
        string[] names = ["sign", "mask", "color"];
        for (int i = 0; i < 3; i++)
        {
            int texture = 0x200 + i * 0x60;
            UInt(0x100 + i * 4, Joaat.Hash(names[i]));
            UInt(0x110 + i * 4, Base + (uint)texture);
            UInt(texture + 0x18, Base + 0x340 + (uint)i * 0x10);
            Text(0x340 + i * 0x10, $"pack:/{names[i]}.dds");
            data[texture + 0x2B] = 1;
            UInt(texture + 0x4C, Base + 0x380 + (uint)i * 0x10);
        }
        // sign: 4 x 4 DXT1, one block
        UShort(0x200 + 0x20, 4);
        UShort(0x200 + 0x22, 4);
        UInt(0x200 + 0x24, 0x31545844);
        data.AsSpan(0x380, 8).Fill(0xAB);
        // mask: 2 x 2 A4R4G4B4
        UShort(0x260 + 0x20, 2);
        UShort(0x260 + 0x22, 2);
        UInt(0x260 + 0x24, 26);
        UShort(0x390, 0xF00F);
        UShort(0x392, 0x1234);
        // color: 1 x 1 A8B8G8R8
        UShort(0x2C0 + 0x20, 1);
        UShort(0x2C0 + 0x22, 1);
        UInt(0x2C0 + 0x24, 32);
        data[0x3A0] = 0x10;

        var textures = Gta4Textures.ReadDictionary(new Gta4Drawables.Resource(data, data.Length), 0, TextureFields.Rdr);

        Assert.Equal(3, textures.Count);
        var sign = textures[Joaat.Hash("sign")];
        Assert.Equal(("sign", 4, 4, TextureFormat.Bc1, 1), (sign.Name, sign.Width, sign.Height, sign.Format, sign.MipLevels));
        Assert.Equal(Enumerable.Repeat((byte)0xAB, 8), sign.Data);
        var mask = textures[Joaat.Hash("mask")];
        Assert.Equal(TextureFormat.B8G8R8A8, mask.Format);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 68, 51, 34, 17, 0, 0, 0, 0, 0, 0, 0, 0 }, mask.Data);
        var color = textures[Joaat.Hash("color")];
        Assert.Equal(TextureFormat.R8G8B8A8, color.Format);
        Assert.Equal(new byte[] { 0x10, 0, 0, 0 }, color.Data);
    }
}
