using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Native.Rdr;

namespace NodeRunner.Tests;

// Red Dead Redemption models built in memory (no game file): a visual dictionary with one triangle, and a fragment whose
// triangle hangs from a bone and whose textures sit at 0x1F0.
public class RdrModelTests
{
    private const uint Base = 0x50000000;
    private static readonly Dictionary<uint, string> ShaderNames = new()
    {
        [Joaat.Hash("rdr2_alpha")] = "rdr2_alpha",
        [Joaat.Hash("rdr2_river_water")] = "rdr2_river_water",
    };

    [Fact]
    public void ReadDictionary_TurnsTheModelZUpAndReadsItsShader()
    {
        var data = new Builder(0x1000);
        data.UInt(0x18, Base + 0x100);
        data.UShort(0x1C, 1);
        data.UInt(0x20, Base + 0x110);
        data.UShort(0x24, 1);
        data.UInt(0x100, Joaat.Hash("box"));
        data.UInt(0x110, Base + 0x200);
        WriteDrawable(data, 0x200, skeleton: 0, modelBone: 0);

        var models = RdrDrawables.ReadDictionary(new Gta4Drawables.Resource(data.Bytes, data.Bytes.Length), ShaderNames);

        var model = Assert.Single(models).Value;
        Assert.Equal(Joaat.Hash("box"), model.NameHash);
        var mesh = Assert.Single(model.Meshes);
        Assert.Equal([new Vector3(1, -3, 2), new Vector3(4, -6, 5), new Vector3(7, -9, 8)], mesh.Positions);
        Assert.Equal("wood", mesh.DiffuseTextureName);
        Assert.Equal(MeshBlendMode.Cutout, mesh.BlendMode);
        Assert.Equal(new Vector3(1, -9, 2), model.BoundsMin);
        Assert.Equal(new ushort[] { 0, 1, 2 }, mesh.Indices);
    }

    [Fact]
    public void ReadFragment_PlacesThePartOnItsBoneAndReadsItsTextures()
    {
        var data = new Builder(0x2000);
        data.UInt(0xB4, Base + 0x200);
        data.UInt(0x1F0, Base + 0x1000);
        WriteDrawable(data, 0x200, skeleton: 0x800, modelBone: 1);
        // Skeleton: two bones, the second under the first; matrices relative to the parent.
        data.UInt(0x800, Base + 0x900);
        data.UInt(0x810, Base + 0xB00);
        data.UShort(0x818, 2);
        data.UInt(0x900 + 0xE0 + 0x10, Base + 0x900);
        WriteTranslation(data, 0xB00, new Vector3(0, 1, 0));
        WriteTranslation(data, 0xB40, new Vector3(2, 0, 0));
        // Texture dictionary: one 4 x 4 DXT1 texture named "wood".
        data.UInt(0x1000 + 0x10, Base + 0x1100);
        data.UShort(0x1000 + 0x14, 1);
        data.UInt(0x1000 + 0x18, Base + 0x1110);
        data.UShort(0x1000 + 0x1C, 1);
        data.UInt(0x1100, Joaat.Hash("wood"));
        data.UInt(0x1110, Base + 0x1200);
        data.UInt(0x1200 + 0x18, Base + 0x1300);
        data.Text(0x1300, "wood.dds");
        data.UShort(0x1200 + 0x20, 4);
        data.UShort(0x1200 + 0x22, 4);
        data.UInt(0x1200 + 0x24, 0x31545844);
        data.Bytes[0x1200 + 0x2B] = 1;
        data.UInt(0x1200 + 0x4C, Base + 0x1400);

        var model = RdrDrawables.ReadFragment(new Gta4Drawables.Resource(data.Bytes, data.Bytes.Length), 7, ShaderNames);

        Assert.NotNull(model);
        // (1, 2, 3) moved by (2, 1, 0) in the game's axes, then turned Z-up.
        Assert.Equal(new Vector3(3, -3, 3), model.Meshes[0].Positions[0]);
        Assert.Equal("wood", Assert.Single(model.EmbeddedTextures.Values).Name);
    }

    [Fact]
    public void ReadDictionary_DrawsRiversAsWater()
    {
        var data = new Builder(0x1000);
        data.UInt(0x18, Base + 0x100);
        data.UShort(0x1C, 1);
        data.UInt(0x20, Base + 0x110);
        data.UShort(0x24, 1);
        data.UInt(0x110, Base + 0x200);
        WriteDrawable(data, 0x200, skeleton: 0, modelBone: 0, shader: "rdr2_river_water");

        var model = Assert.Single(RdrDrawables.ReadDictionary(new Gta4Drawables.Resource(data.Bytes, data.Bytes.Length), ShaderNames)).Value;

        Assert.Equal(MeshBlendMode.Water, Assert.Single(model.Meshes).BlendMode);
    }

    // Drawable -> one model -> one geometry: a triangle of float positions, its shader "rdr2_alpha" with a number then
    // the texture "Wood".
    private static void WriteDrawable(Builder data, int at, int skeleton, byte modelBone, string shader = "rdr2_alpha")
    {
        data.UInt(at + 0x08, Base + 0x300);
        if (skeleton > 0)
            data.UInt(at + 0x0C, Base + (uint)skeleton);
        data.UInt(at + 0x40, Base + 0x280);
        data.UInt(0x280, Base + 0x290);
        data.UShort(0x284, 1);
        data.UInt(0x290, Base + 0x400);
        data.UInt(0x400 + 0x04, Base + 0x420);
        data.UShort(0x400 + 0x08, 1);
        data.UInt(0x400 + 0x10, Base + 0x430);
        data.Bytes[0x400 + 0x17] = modelBone;
        data.UInt(0x420, Base + 0x500);
        data.UInt(0x500 + 0x0C, Base + 0x600);
        data.UInt(0x500 + 0x1C, Base + 0x680);
        data.UInt(0x600 + 0x04, 3);
        data.UInt(0x600 + 0x0C, 12);
        data.UInt(0x600 + 0x10, Base + 0x700);
        data.UInt(0x600 + 0x18, Base + 0x6C0);
        data.UInt(0x6C0, 1); // position only
        data.UInt(0x6C0 + 0x08, 6); // three floats
        data.UInt(0x680 + 0x04, 3);
        data.UInt(0x680 + 0x08, Base + 0x6A0);
        data.UShort(0x6A0, 0);
        data.UShort(0x6A2, 1);
        data.UShort(0x6A4, 2);
        for (int i = 0; i < 9; i++)
            data.Float(0x700 + i * 4, i + 1);

        data.UInt(0x300 + 0x08, Base + 0x320);
        data.UShort(0x300 + 0x0C, 1);
        data.UInt(0x320, Base + 0x340);
        data.UInt(0x340, Base + 0x380);
        data.UInt(0x340 + 0x04, Joaat.Hash(shader));
        data.Bytes[0x340 + 0x08] = 2;
        data.UInt(0x380, 0x0109);
        data.UInt(0x388, 0x0100);
        data.UInt(0x38C, Base + 0x3C0);
        data.UInt(0x3C0 + 0x18, Base + 0x3E0);
        data.Text(0x3E0, "pack:/Wood.dds");
    }

    private static void WriteTranslation(Builder data, int at, Vector3 position)
    {
        data.Float(at, 1);
        data.Float(at + 20, 1);
        data.Float(at + 40, 1);
        data.Float(at + 48, position.X);
        data.Float(at + 52, position.Y);
        data.Float(at + 56, position.Z);
    }

    private sealed class Builder(int size)
    {
        public byte[] Bytes { get; } = new byte[size];

        public void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Bytes.AsSpan(at), value);

        public void UShort(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Bytes.AsSpan(at), value);

        public void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(Bytes.AsSpan(at), value);

        public void Text(int at, string value) => Encoding.ASCII.GetBytes(value + "\0").CopyTo(Bytes, at);
    }
}
