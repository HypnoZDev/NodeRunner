using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Water;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class WaterEditsTests
{
    private const string Xml = """
        <?xml version="1.0" encoding = "UTF-8"?>
        <WaterData>
          <WaterQuads>
            <Item>
              <minX value="-1592" />
              <maxX value="-1304" />
              <minY value="-1744" />
              <maxY value="-1624" />
              <Type value="0" />
              <IsInvisible value="false" />
              <HasLimitedDepth value="false" />
              <z value="0.0" />
              <a1 value="26" />
              <a2 value="26" />
              <a3 value="80" />
              <a4 value="26" />
              <NoStencil value="false" />
            </Item>
            <Item>
              <minX value="10" />
              <maxX value="20" />
              <minY value="30" />
              <maxY value="40" />
              <Type value="2" />
              <IsInvisible value="true" />
              <HasLimitedDepth value="false" />
              <z value="30.5" />
              <a1 value="26" />
              <a2 value="26" />
              <a3 value="26" />
              <a4 value="26" />
              <NoStencil value="false" />
            </Item>
          </WaterQuads>
          <CalmingQuads>
            <Item>
              <minX value="1752" />
              <maxX value="2076" />
              <minY value="216" />
              <maxY value="800" />
              <fDampening value="0.05" />
            </Item>
          </CalmingQuads>
          <WaveQuads>
            <Item>
              <minX value="1664" />
              <maxX value="1988" />
              <minY value="-120" />
              <maxY value="132" />
              <Amplitude value="1.5" />
              <XDirection value="-0.603208" />
              <YDirection value="-0.797584" />
            </Item>
          </WaveQuads>
        </WaterData>
        """;

    private static WaterMap Load()
    {
        var files = new GameContentTests.FakeGameFiles();
        files.SetContent(WaterMap.WaterFiles[0], Xml);
        return WaterMap.Load(files);
    }

    private static readonly WaterRef Sea = new(0, WaterKind.Surface, 0);
    private static readonly WaterRef Hidden = new(0, WaterKind.Surface, 1);
    private static readonly WaterRef Calm = new(0, WaterKind.Calm, 0);

    [Fact]
    public void Every_item_is_read_with_all_its_values()
    {
        var water = Load();
        var sea = water.Original(Sea)!.Value;
        Assert.Equal(-1592f, sea.MinX);
        Assert.Equal(80, sea.Alpha3);
        var hidden = water.Original(Hidden)!.Value;
        Assert.True(hidden.Invisible);
        Assert.Equal(WaterQuadShape.WithoutSouthEast, hidden.Shape);
        Assert.Equal(30.5f, hidden.Z);
        Assert.Equal(0.05f, water.Original(Calm)!.Value.Dampening);
        Assert.Equal(new Vector2(-0.603208f, -0.797584f), water.Original(new WaterRef(0, WaterKind.Waves, 0))!.Value.Direction);
        Assert.Null(water.Original(new WaterRef(0, WaterKind.Calm, 1)));

        // The invisible surface is not drawn.
        Assert.Single(water.Quads);
        Assert.Single(water.Calming);
        Assert.Single(water.Waves);
    }

    [Fact]
    public void Changes_are_shown_and_go_back()
    {
        var water = Load();
        var edits = new WaterEdits();
        var sea = water.Original(Sea)!.Value;
        int revision = water.Revision;

        edits.Set(Sea, sea with { Z = 12f });
        edits.Set(Hidden, water.Original(Hidden)!.Value with { Invisible = false });
        water.Apply(edits);
        Assert.True(water.Revision > revision);
        Assert.Equal(2, water.Quads.Count);
        Assert.Equal(12f, water.HeightAt(-1500f, -1700f));

        edits.Set(Sea, null);
        edits.Set(Hidden, null);
        water.Apply(edits);
        Assert.Single(water.Quads);
        Assert.Equal(0f, water.HeightAt(-1500f, -1700f));
    }

    [Fact]
    public void Sides_go_by_the_games_even_metres()
    {
        var area = new WaterArea(WaterKind.Surface, 10.6f, 9f, 3f, 3.2f).Snapped();
        Assert.Equal(new Vector4(8f, 10f, 4f, 6f), new Vector4(area.MinX, area.MaxX, area.MinY, area.MaxY));
    }

    [Fact]
    public void Changes_are_kept_in_the_project()
    {
        var water = Load();
        var edits = new WaterEdits();
        var changed = water.Original(Sea)!.Value with { Z = 4.5f, Shape = WaterQuadShape.WithoutNorthWest, Alpha2 = 60, NoStencil = true };
        edits.Set(Sea, changed);
        edits.Set(Calm, water.Original(Calm)!.Value with { Dampening = 0.5f });

        var back = WaterEdits.FromJson(edits.ToJson());
        Assert.True(back.TryGet(Sea, out var sea));
        Assert.Equal(changed, sea);
        Assert.True(back.TryGet(Calm, out var calm));
        Assert.Equal(0.5f, calm.Dampening);
        Assert.Equal(2, back.Count);
    }

    [Fact]
    public void A_change_is_shared_in_an_online_session_and_undone()
    {
        var water = Load();
        var before = water.Original(Sea)!.Value;
        var after = before.Moved(new Vector3(4f, -2f, 1.5f));
        var mine = new WaterEdits();
        var edit = new WaterAreaEdit(mine, Sea, null, after, "eau");
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var library = new MapLibrary();
        var message = codecs.Encode(edit, library);
        var theirs = new WaterEdits();
        var received = codecs.Apply(message, new EditContext { Library = library, Water = theirs });

        Assert.True(theirs.TryGet(Sea, out var shared));
        Assert.Equal(after, shared);
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }
}
