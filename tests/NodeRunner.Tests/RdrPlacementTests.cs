using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Native.Rdr;

namespace NodeRunner.Tests;

// Red Dead Redemption placements (no game file): sector records, the cached index, which places make the map.
public class RdrPlacementTests
{
    private const uint Base = 0x50000000;

    [Fact]
    public void Sector_ReadsTheRecordsTurnedZUp()
    {
        var data = new byte[0x400];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        // A record turned a quarter turn around the game's vertical axis (Y), standing at (10, 2, 30).
        const int record = 0x100;
        UInt(record, 0x01913300);
        float[] rows = [0, 0, -1, 0, 1, 0, 1, 0, 0, 10, 2, 30];
        for (int row = 0; row < 4; row++)
        {
            for (int k = 0; k < 3; k++)
                Float(record + 0x40 + row * 16 + k * 4, rows[row * 3 + k]);
            UInt(record + 0x40 + row * 16 + 12, 0x7F800001);
        }
        Float(record + 0x80, 10);
        Float(record + 0x84, 3);
        Float(record + 0x88, 30);
        Float(record + 0x8C, 1.5f);
        UInt(record + 0xA0, Joaat.Hash("i_gen_barrel01x"));
        UInt(record + 0xB8, Base + 0x300);
        Encoding.ASCII.GetBytes("i_gen_barrel01x\0").CopyTo(data, 0x300);
        // Same identifier without the matrix markers: not a record.
        UInt(0x20, 0x01913300);

        var placement = Assert.Single(RdrSector.Read(new Gta4Drawables.Resource(data, data.Length)));

        Assert.Equal(Joaat.Hash("i_gen_barrel01x"), placement.ModelHash);
        Assert.Equal("i_gen_barrel01x", placement.Name);
        Assert.Equal(new Vector3(10, -30, 2), placement.Transform.Translation);
        // The game's X axis, turned to its -Z (north in NodeRunner's axes)...
        var east = Vector3.TransformNormal(Vector3.UnitX, placement.Transform);
        Assert.True(Vector3.Distance(new Vector3(0, 1, 0), east) < 1e-5f, east.ToString());
        // ...and the vertical stays vertical.
        Assert.True(Vector3.Distance(Vector3.UnitZ, Vector3.TransformNormal(Vector3.UnitZ, placement.Transform)) < 1e-5f);
        Assert.Equal(new Vector3(10, -30, 3), placement.SphereCenter);
        Assert.Equal(1.5f, placement.SphereRadius);
    }

    [Fact]
    public void Sector_MarksTheOtherStatesOfABuilding()
    {
        var data = new byte[0x1000];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        void Text(int at, string text) => Encoding.ASCII.GetBytes(text + "\0").CopyTo(data, at);
        void Record(int at, string name, int nameAt)
        {
            UInt(at, 0x01913300);
            for (int row = 0; row < 4; row++)
            {
                if (row < 3)
                    Float(at + 0x40 + row * 20, 1);
                UInt(at + 0x40 + row * 16 + 12, 0x7F800001);
            }
            UInt(at + 0xA0, Joaat.Hash(name));
            UInt(at + 0xB8, Base + (uint)nameAt);
            Text(nameAt, name);
        }
        void Group(int at, int nameAt, int boxAt, float minX, float maxX, int record)
        {
            UInt(at, 0x01909C38);
            UInt(at + 0x08, Base + (uint)nameAt);
            UInt(at + 0x24, Base + (uint)boxAt);
            Float(boxAt, minX);
            Float(boxAt + 0x10, maxX);
            Float(boxAt + 0x18, 10);
            UInt(at + 0xFC, Base + (uint)record);
            UInt(at + 0x100, 1);
        }
        Record(0x100, "beh_house01x", 0xE00);
        Record(0x1E0, "beh_house02x", 0xE20);
        Record(0x2C0, "beh_fence02x", 0xE40);
        Group(0x400, 0xE00, 0xD00, 0, 10, 0x100);
        Group(0x600, 0xE20, 0xD40, 0, 10.5f, 0x1E0);
        // Same name but elsewhere: another fence, not another state.
        Text(0xE60, "beh_fence01x");
        Group(0x800, 0xE60, 0xD80, 50, 60, 0x2C0);
        Group(0xA00, 0xE40, 0xDC0, 0, 10, 0x2C0);

        var placements = RdrSector.Read(new Gta4Drawables.Resource(data, data.Length));

        Assert.Equal(["beh_house02x"], placements.Where(p => p.Variant).Select(p => p.Name));
        Assert.Equal(3, placements.Count);
    }

    [Fact]
    public void Sector_ReadsTheSharedPropsOfAGroup()
    {
        var data = new byte[0x400];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        void Half(int at, float value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), BitConverter.HalfToUInt16Bits((Half)value));
        const int group = 0x000, list = 0x200;
        UInt(group, 0x01909C38);
        UInt(group + 0xD4, Base + list);
        UInt(group + 0xD8, 1);
        // A theatre chair turned a quarter turn around the game's vertical axis (Y), standing at (10, 2, 30).
        UInt(list, Base + 0x300);
        Encoding.ASCII.GetBytes("p_gen_chairtheater01x\0").CopyTo(data, 0x300);
        Half(list + 0x0A, MathF.PI / 2);
        Float(list + 0x10, 10);
        Float(list + 0x14, 2);
        Float(list + 0x18, 30);

        var chair = Assert.Single(RdrSector.Read(new Gta4Drawables.Resource(data, data.Length)));

        Assert.True(chair.Prop);
        Assert.Equal(Joaat.Hash("p_gen_chairtheater01x"), chair.ModelHash);
        Assert.Equal(new Vector3(10, -30, 2), chair.Transform.Translation);
        // As the records: the game's X axis turned to its -Z (north), the vertical kept.
        var east = Vector3.TransformNormal(Vector3.UnitX, chair.Transform);
        Assert.True(Vector3.Distance(new Vector3(0, 1, 0), east) < 1e-3f, east.ToString());
        Assert.True(Vector3.Distance(Vector3.UnitZ, Vector3.TransformNormal(Vector3.UnitZ, chair.Transform)) < 1e-3f);
    }

    [Fact]
    public void Sector_ReadsTheLampsButNotTheCutsceneLights()
    {
        var data = new byte[0x400];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        void Half(int at, float value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), BitConverter.HalfToUInt16Bits((Half)value));
        void Light(int at, uint flags, string name, int nameAt)
        {
            Float(at, 10);
            Float(at + 4, 2);
            Float(at + 8, 30);
            UInt(at + 0x0C, 0x7FC00001);
            UInt(at + 0x1C, 0x7F800001);
            Half(at + 0x28, 1f);
            Half(at + 0x2A, 0.84f);
            Half(at + 0x2C, 0.48f);
            UInt(at + 0x60, flags);
            Float(at + 0x64, 4);
            Float(at + 0x68, 0.5f);
            UInt(at + 0x88, Base + (uint)nameAt);
            Encoding.ASCII.GetBytes(name + "\0").CopyTo(data, nameAt);
        }
        Light(0x000, 0x86E, "blk_bank01props01x_night_light_lamp_oil_01Shape", 0x300);
        Light(0x100, 0x92A, "cscam_3_n_01Shape", 0x340);
        Light(0x200, 0x86F, "torch01Shape", 0x360);

        var lights = RdrSector.ReadLights(new Gta4Drawables.Resource(data, data.Length));

        Assert.Equal(2, lights.Count);
        Assert.Equal(new Vector3(10, -30, 2), lights[0].Position);
        Assert.Equal(4f, lights[0].Reach);
        Assert.Equal(0.5f, lights[0].Intensity);
        Assert.True(Vector3.Distance(new Vector3(1f, 0.84f, 0.48f), lights[0].Color) < 1e-3f);
        Assert.False(lights[0].AlwaysOn);
        Assert.True(lights[1].AlwaysOn);
    }

    [Fact]
    public void Index_IsSavedAndReadBackForTheSameArchivesOnly()
    {
        var index = new RdrIndex
        {
            Stamp = 42,
            Models = new Dictionary<uint, RdrModelEntry>
            {
                [1] = new(@"game\a.rpf\a\b.wvd", new Vector3(-1, -2, -3), new Vector3(1, 2, 3)),
                [2] = new(@"game\a.rpf\a\b.wvd", Vector3.Zero, Vector3.One),
            },
            Textures = new Dictionary<uint, string> { [7] = @"game\mapres.rpf\mapres\smic_x.wtd" },
            Fragments = new Dictionary<uint, RdrModelEntry> { [5] = new(@"game\fragments.rpf\fragments\st_agave01x.wft", -Vector3.One, Vector3.One) },
            Terrain = [new(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_1\tile_1_2.wvd", 1, 9, -Vector3.One, Vector3.One)],
        };
        var file = new MemoryStream();
        index.Save(file);

        file.Position = 0;
        var read = RdrIndex.Load(file, 42);
        file.Position = 0;
        var other = RdrIndex.Load(file, 43);
        var damaged = RdrIndex.Load(new MemoryStream(file.ToArray()[..(int)(file.Length / 2)]), 42);

        Assert.NotNull(read);
        Assert.Equal(index.Models[1], read.Models[1]);
        Assert.Equal(index.Models[2], read.Models[2]);
        Assert.Equal(@"game\mapres.rpf\mapres\smic_x.wtd", read.Textures[7]);
        Assert.Equal(index.Terrain[0], Assert.Single(read.Terrain));
        Assert.Equal(index.Fragments[5], read.Fragments[5]);
        Assert.Null(other);
        Assert.Null(damaged);
    }

    [Theory]
    [InlineData(@"game\redemption\territory_swall\armadillo.rpf", true)]
    [InlineData(@"game\redemption\territory_swall\masonbridgebefore.rpf", true)]
    [InlineData(@"game\redemption\territory_swall\masonbridgeafter.rpf", false)]
    [InlineData(@"game\redemption\territory_swall\dlc01x.rpf", false)]
    [InlineData(@"game\mapres.rpf", false)]
    public void Scene_KeepsTheStoryPlaces(string archive, bool kept) => Assert.Equal(kept, RdrScene.IsPlaceArchive(archive));

    [Theory]
    [InlineData(@"game\redemption\territory_swall\armadillo.rpf\armadillo\arm_saloon01x\arm_saloon01x.wvd", true)]
    [InlineData(@"game\redemption\territory_swall\armadillo.rpf\armadillo\arm_saloon01x\arm_saloon01x_med.wvd", false)]
    [InlineData(@"game\fragments.rpf\fragments\wagon02x.wvd", false)]
    public void Index_TakesThePlaceModelFiles(string path, bool taken) => Assert.Equal(taken, RdrIndex.IsPlaceModelFile(path));

    [Theory]
    [InlineData(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_1\tile_100_-8.wvd", 1)]
    [InlineData(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_3\tile_1_1.wvd", 3)]
    [InlineData(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_0\tile_100_-8.wvd", 0)]
    [InlineData(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\resource_4\tile_1_1.wvd", -1)]
    [InlineData(@"game\terrainlodres.rpf\terrainlodres\territory_swall_noid\lod.wtl", -1)]
    public void Index_TakesTheGroundLevels(string path, int level) => Assert.Equal(level, RdrIndex.TerrainLevel(path));

    [Fact]
    public void Trees_ReadThePlantsOfEachSpecies()
    {
        var data = new byte[0x400];
        void UInt(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void UShort(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), value);
        // Two species, a box from (100, 10, 200) sized (64, 8, 32), one cell holding one agave then two cacti.
        UInt(0x18, Base + 0x200);
        UShort(0x1C, 2);
        Encoding.ASCII.GetBytes("st_agave01.spt").CopyTo(data, 0x200);
        Encoding.ASCII.GetBytes("st_cholloCactus01.spt").CopyTo(data, 0x220);
        Float(0x60, 100);
        Float(0x64, 10);
        Float(0x68, 200);
        Float(0x70, 64);
        Float(0x74, 8);
        Float(0x78, 32);
        UInt(0x90, Base + 0x100);
        UShort(0x94, 1);
        UInt(0x100 + 0x10, Base + 0x300);
        UShort(0x100 + 0x14, 3);
        UInt(0x100 + 0x20, Base + 0x340);
        UShort(0x100 + 0x24, 5);
        ushort[] runs = [0, 0, 1, 1, 3];
        for (int i = 0; i < runs.Length; i++)
            UShort(0x340 + i * 2, runs[i]);
        UShort(0x300, 0);
        UShort(0x302, 0);
        UShort(0x304, 0);
        UShort(0x308, ushort.MaxValue);
        UShort(0x30A, ushort.MaxValue);
        UShort(0x30C, ushort.MaxValue);

        var trees = RdrTrees.Read(new Gta4Drawables.Resource(data, data.Length));

        Assert.Equal(3, trees.Count);
        Assert.Equal(new RdrTree("st_agave01x", new Vector3(100, -200, 10)), trees[0]);
        Assert.Equal("st_chollocactus01x", trees[1].Model);
        Assert.Equal(new Vector3(164, -232, 18), trees[1].Position);
        Assert.Equal(RdrTrees.TurnAt(trees[1].Position), RdrTrees.TurnAt(trees[1].Position));
    }
}
