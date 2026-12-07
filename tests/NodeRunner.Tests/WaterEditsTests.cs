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
        var edit = new WaterAreaEdit(mine, Sea, WaterState.Unchanged, new WaterState(after, false), "eau");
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

    [Fact]
    public void Added_and_deleted_items_are_shown_kept_and_shared()
    {
        var water = Load();
        var edits = new WaterEdits();
        var lake = new WaterArea(WaterKind.Surface, 100f, 140f, 200f, 260f) { Z = 50f, Alpha1 = 26, Alpha2 = 26, Alpha3 = 26, Alpha4 = 26 };
        var added = WaterEdits.NewRef(WaterKind.Surface);
        Assert.True(WaterEdits.IsAdded(added));

        var add = new WaterAreaEdit(edits, added, WaterState.Unchanged, new WaterState(lake, false), "ajouter");
        var delete = new WaterAreaEdit(edits, Sea, WaterState.Unchanged, new WaterState(null, true), "supprimer");
        add.Redo();
        delete.Redo();
        water.Apply(edits);
        Assert.Single(water.Quads);
        Assert.Equal(50f, water.HeightAt(120f, 230f));
        Assert.Null(water.Current(Sea, edits));
        Assert.Equal(lake, water.Current(added, edits));
        Assert.Contains(water.Areas(edits), a => a.Ref == added);

        var back = WaterEdits.FromJson(edits.ToJson());
        Assert.True(back.IsDeleted(Sea));
        Assert.True(back.TryGet(added, out var kept));
        Assert.Equal(lake, kept);

        var codecs = EditCodecs.ForEditor();
        var library = new MapLibrary();
        var theirs = new WaterEdits();
        var context = new EditContext { Library = library, Water = theirs };
        codecs.Apply(codecs.Encode(add, library), context);
        var deleted = codecs.Apply(codecs.Encode(delete, library), context);
        Assert.True(theirs.IsDeleted(Sea));
        Assert.True(theirs.TryGet(added, out _));
        deleted.Undo();
        Assert.False(theirs.IsDeleted(Sea));

        delete.Undo();
        add.Undo();
        Assert.True(edits.IsEmpty);
    }

    [Fact]
    public void The_exported_water_file_holds_every_item_with_the_changes()
    {
        var water = Load();
        var edits = new WaterEdits();
        edits.Set(Calm, new WaterState(null, true));
        var lake = new WaterArea(WaterKind.Surface, 100f, 140f, 200f, 260f) { Z = 50.25f, Alpha1 = 26, Alpha2 = 26, Alpha3 = 26, Alpha4 = 26 };
        edits.Set(WaterEdits.NewRef(WaterKind.Surface), lake);

        var areas = WaterMap.ReadAreas(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(water.WriteXml(edits))));
        Assert.Equal(3, areas[(int)WaterKind.Surface].Count);
        Assert.Equal(water.Original(Hidden), areas[(int)WaterKind.Surface][1]);
        Assert.Equal(lake, areas[(int)WaterKind.Surface][2]);
        Assert.Empty(areas[(int)WaterKind.Calm]);
        Assert.Equal(water.Original(new WaterRef(0, WaterKind.Waves, 0)), areas[(int)WaterKind.Waves][0]);

        string manifest = FiveMResource.BuildManifest("a", "1", [], water: true);
        Assert.Contains("'water.xml'", manifest);
        Assert.Contains("client_script 'noderunner_water.lua'", manifest);
        Assert.Contains("LoadWaterFromPath(GetCurrentResourceName(), 'water.xml')", FiveMResource.WaterScript());
    }

    [Fact]
    public void The_check_finds_water_in_the_air_under_the_ground_or_over_another_surface()
    {
        var lake = new WaterArea(WaterKind.Surface, 0f, 20f, 0f, 20f) { Z = 50f };
        var high = new WaterArea(WaterKind.Surface, 100f, 120f, 0f, 20f) { Z = 80f };
        var buried = new WaterArea(WaterKind.Surface, 200f, 220f, 0f, 20f) { Z = 40f };
        var over = new WaterArea(WaterKind.Surface, 10f, 30f, 10f, 30f) { Z = 52f };
        var refs = Enumerable.Range(0, 4).Select(i => new WaterRef(0, WaterKind.Surface, i)).ToArray();
        (WaterRef, WaterArea)[] all = [(refs[0], lake), (refs[1], high), (refs[2], buried), (refs[3], over)];
        // Ground at 45 m everywhere, at 60 m around the buried one.
        float? Ground(Vector3 p) => p.X >= 200f ? MathF.Min(60f, p.Z) : MathF.Min(45f, p.Z);

        var issues = WaterCheck.Check(all, r => r != refs[0], Ground);
        Assert.Contains(issues, i => i.Problem == WaterCheck.Problem.Floating && i.Item == refs[1]);
        Assert.Contains(issues, i => i.Problem == WaterCheck.Problem.Buried && i.Item == refs[2]);
        Assert.Contains(issues, i => i.Problem == WaterCheck.Problem.Overlap && i.Item == refs[3]);
        Assert.DoesNotContain(issues, i => i.Item == refs[0]);
    }
}
