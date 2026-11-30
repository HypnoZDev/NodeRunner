using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using NodeRunner.Data.Native.Rdr;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Tests;

public class RdrGrassTests
{
    [Fact]
    public void Looks_give_the_texture_and_its_clip_area()
    {
        var looks = RdrGrass.ReadLooks("""
            Count 2
            "hen_grass03" "hen_grass03" 1 cliparea 0.1 0.9 0.02 0.7
            "grass" "grass_desert01" 1 cliparea 0.0 1.0 0.0 1.0
            """);

        Assert.Equal(2, looks.Count);
        Assert.Equal("hen_grass03_out", looks["hen_grass03"].Texture);
        Assert.Equal(new Vector4(0.1f, 0.9f, 0.02f, 0.7f), looks["hen_grass03"].Clip);
        Assert.Equal("grass_desert01_out", looks["GRASS"].Texture);
    }

    [Fact]
    public void A_patch_becomes_one_model_of_cards_around_its_middle()
    {
        var res = new Resource(File(), 0x1000);
        var patches = RdrGrass.Read(res);
        var patch = Assert.Single(patches);
        Assert.Equal("hen_grass03", patch.Kind);
        Assert.Equal(2, patch.Tufts);
        // Game axes (x, up, z) turned Z-up (x, -z, up).
        Assert.Equal(new Vector3(100f, -232f, 10f), patch.Min);
        Assert.Equal(new Vector3(132f, -200f, 20f), patch.Max);

        var looks = RdrGrass.ReadLooks("\"hen_grass03\" \"hen_grass03\" 1 cliparea 0 1 0 1");
        var model = Assert.Single(RdrGrass.Models(res, @"grassres\grass_instancefile_00000000.wsg", looks)).Value;
        var mesh = Assert.Single(model.Meshes);
        Assert.Equal("hen_grass03_out", mesh.DiffuseTextureName);
        Assert.Equal(12, mesh.Positions.Length);
        Assert.Equal(24, mesh.Indices.Length);
        // First tuft at the box's minimum corner (fractions 0): middle of the bottom row, around the patch's middle.
        Assert.Equal(new Vector3(-16f, 16f, -5f), mesh.Positions[1]);
        Assert.All(mesh.Positions, p => Assert.InRange(p.Z, model.BoundsMin.Z, model.BoundsMax.Z));
    }

    // One patch of two tufts: the list at 0x100, the patch at 0x200, its tufts at 0x300 (data at 0x380), its kind at 0x400.
    private static byte[] File()
    {
        var data = new byte[0x1000];
        void Int(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        Int(0x08, 0x50000100);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x0C), 1);
        Int(0x100, 0x50000200);
        (float x, float up, float z) max = (132f, 20f, 232f), min = (100f, 10f, 200f);
        Float(0x210, max.x); Float(0x214, max.up); Float(0x218, max.z);
        Float(0x220, min.x); Float(0x224, min.up); Float(0x228, min.z);
        Int(0x258, 0x50000300);
        Int(0x260, 0x50000400);
        Int(0x304, 2);
        Int(0x310, 0x50000380);
        data[0x380 + 3] = 255;
        data[0x384] = 255; data[0x385] = 255; data[0x386] = 255; data[0x387] = 128;
        Encoding.ASCII.GetBytes("hen_grass03").CopyTo(data, 0x400);
        return data;
    }
}
