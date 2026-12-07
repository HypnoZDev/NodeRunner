using System.Numerics;
using NodeRunner.Data.Audio;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class AudioEditsTests
{
    private static AmbientZone Box(Vector3 centre, Vector3 size, float angle = 0f, AudioZoneVolume? activation = null)
    {
        var volume = new AudioZoneVolume(centre, size, angle);
        return new AmbientZone(0x1234, 5, AudioZoneShape.Box, activation ?? volume, volume, 0.5f, 0.1f, 0.4f, 0xA, 0xB, 0xC, 0xD, 2,
            [0x11u, 0x22u], [new DirectionalAmbience(0x33, 0.5f)], "game.dat151.rel") { Raw = [37, 0, 0, 0, 1, 2, 3] };
    }

    private static StaticEmitter Emitter() =>
        new(0x5678, 1, 0x99, 0, new Vector3(1, 2, 3), 2f, 20f, -300, 0, 0, 1200, 360, "game.dat151.rel") { Raw = [6, 0, 0, 0, 9] };

    [Fact]
    public void Moving_a_zone_moves_its_activation_box_too()
    {
        var zone = Box(new Vector3(10, 10, 5), new Vector3(4, 4, 4), activation: new AudioZoneVolume(new Vector3(12, 10, 5), new Vector3(8, 8, 8), 0));

        var moved = AudioZoneEditing.Moved(zone, new Vector3(1, 2, 3));

        Assert.Equal(new Vector3(11, 12, 8), moved.Positioning.Centre);
        Assert.Equal(new Vector3(13, 12, 8), moved.Activation.Centre);
        Assert.Equal(zone.Activation.Size, moved.Activation.Size);
    }

    [Fact]
    public void Pulling_a_side_keeps_the_other_side_and_the_shared_activation_follows()
    {
        var zone = Box(new Vector3(0, 0, 0), new Vector3(4, 2, 2));

        var wider = AudioZoneEditing.Resized(zone, 0, 1, 2f);

        Assert.Equal(new Vector3(6, 2, 2), wider.Positioning.Size);
        Assert.Equal(new Vector3(1, 0, 0), wider.Positioning.Centre);
        Assert.Equal(wider.Positioning, wider.Activation);
        Assert.Equal(AudioZoneEditing.MinSize, AudioZoneEditing.Resized(zone, 1, -1, -10f).Positioning.Size.Y);
    }

    [Fact]
    public void A_turned_box_pulls_along_its_own_axis()
    {
        var zone = Box(Vector3.Zero, new Vector3(4, 2, 2), angle: 90);

        var longer = AudioZoneEditing.Resized(zone, 0, 1, 2f);

        Assert.Equal(0f, longer.Positioning.Centre.X, 4);
        Assert.Equal(1f, longer.Positioning.Centre.Y, 4);
    }

    [Fact]
    public void Turning_keeps_whole_degrees_and_turns_the_activation_box_around_the_zone()
    {
        var zone = Box(Vector3.Zero, new Vector3(4, 4, 4), angle: 350, activation: new AudioZoneVolume(new Vector3(10, 0, 0), new Vector3(8, 8, 8), 350));

        var turned = AudioZoneEditing.Turned(zone, 20.4f);

        Assert.Equal(10f, turned.Positioning.RotationDegrees);
        Assert.Equal(10f, turned.Activation.RotationDegrees);
        Assert.Equal(10f * MathF.Cos(20.4f * MathF.PI / 180f), turned.Activation.Centre.X, 3);
    }

    [Fact]
    public void Changes_are_kept_in_the_project_file()
    {
        var edits = new AudioEdits();
        var zone = AudioZoneEditing.Moved(Box(Vector3.Zero, new Vector3(4, 4, 4)), new Vector3(1, 0, 0));
        edits.Set(new AudioItemRef(AudioItemKind.Zone, zone.NameHash), new AudioState(zone, null, false));
        edits.Set(new AudioItemRef(AudioItemKind.Emitter, 0x5678), new AudioState(null, Emitter(), false));
        edits.Set(new AudioItemRef(AudioItemKind.Emitter, 0x9999), new AudioState(null, null, true));

        var read = AudioEdits.FromJson(edits.ToJson());

        Assert.True(AudioEdits.Same(zone, read.Zones[zone.NameHash]));
        Assert.True(AudioEdits.Same(Emitter(), read.Emitters[0x5678]));
        Assert.True(read.IsDeleted(new AudioItemRef(AudioItemKind.Emitter, 0x9999)));
    }

    [Fact]
    public void The_shown_zones_take_the_changes()
    {
        var game = Box(Vector3.Zero, new Vector3(4, 4, 4));
        var other = game with { NameHash = 0x4321 };
        var moved = AudioZoneEditing.Moved(game, Vector3.UnitZ);
        var edits = new AudioEdits();
        edits.Set(new AudioItemRef(AudioItemKind.Zone, game.NameHash), new AudioState(moved, null, false));
        edits.Set(new AudioItemRef(AudioItemKind.Zone, other.NameHash), new AudioState(null, null, true));

        var shown = edits.Apply([game, other]);

        Assert.Same(moved, Assert.Single(shown));
    }

    [Fact]
    public void Codec_shares_a_zone_change()
    {
        var mine = new AudioEdits();
        var zone = AudioZoneEditing.Turned(Box(Vector3.Zero, new Vector3(4, 4, 4)), 45);
        var item = new AudioItemRef(AudioItemKind.Zone, zone.NameHash);
        var edit = new AudioItemEdit(mine, item, AudioState.Unchanged, new AudioState(zone, null, false), "zone audio : tourner");
        edit.Redo();

        var codecs = EditCodecs.ForEditor();
        var library = new MapLibrary();
        var theirs = new AudioEdits();
        var received = codecs.Apply(codecs.Encode(edit, library), new EditContext { Library = library, Audio = theirs });

        Assert.True(AudioEdits.Same(zone, theirs.Zones[zone.NameHash]));
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }

    [Fact]
    public void Added_items_come_after_the_game_and_deleted_ones_are_left_out()
    {
        var game = Box(Vector3.Zero, new Vector3(4, 4, 4));
        var other = Box(Vector3.One, new Vector3(2, 2, 2)) with { NameHash = 0x4321 };
        var added = Box(new Vector3(50, 0, 0), new Vector3(20, 20, 10)) with { NameHash = 0x9999, File = "" };
        var edits = new AudioEdits();

        var add = new AudioItemEdit(edits, new AudioItemRef(AudioItemKind.Zone, added.NameHash), AudioState.Unchanged,
            new AudioState(added, null, false), "add");
        add.Redo();
        var delete = new AudioItemEdit(edits, new AudioItemRef(AudioItemKind.Zone, game.NameHash), AudioState.Unchanged,
            new AudioState(null, null, true), "delete");
        delete.Redo();

        Assert.Equal([other.NameHash, added.NameHash], edits.Apply([game, other]).Select(z => z.NameHash));
        var back = AudioEdits.FromJson(edits.ToJson());
        Assert.True(back.IsDeleted(new AudioItemRef(AudioItemKind.Zone, game.NameHash)));
        Assert.True(AudioEdits.Same(added, back.Zones[added.NameHash]));

        delete.Undo();
        add.Undo();
        Assert.True(edits.IsEmpty);
        Assert.Equal([game.NameHash, other.NameHash], edits.Apply([game, other]).Select(z => z.NameHash));
    }

    [Fact]
    public void Export_lists_only_added_items_and_silences_deleted_game_ones()
    {
        var game = Box(Vector3.Zero, new Vector3(4, 4, 4));
        var gone = Box(Vector3.One, new Vector3(2, 2, 2)) with { NameHash = 0x4321 };
        var emitter = Emitter();
        var data = AudioGameData.Of([game, gone], [emitter]);
        var edits = new AudioEdits();
        var changed = AudioZoneEditing.Moved(game, new Vector3(5, 0, 0));
        var added = Box(new Vector3(50, 0, 0), new Vector3(20, 20, 10)) with { NameHash = 0x9999, File = "" };
        var addedEmitter = emitter with { NameHash = 0x7777, File = "" };
        edits.Set(new AudioItemRef(AudioItemKind.Zone, game.NameHash), new AudioState(changed, null, false));
        edits.Set(new AudioItemRef(AudioItemKind.Zone, added.NameHash), new AudioState(added, null, false));
        edits.Set(new AudioItemRef(AudioItemKind.Zone, gone.NameHash), new AudioState(null, null, true));
        edits.Set(new AudioItemRef(AudioItemKind.Emitter, addedEmitter.NameHash), new AudioState(null, addedEmitter, false));

        var export = AudioZoneExport.Build(edits, data);

        Assert.Equal([game.NameHash, added.NameHash, gone.NameHash], export.Zones.Select(z => z.NameHash));
        var silent = export.Zones.Single(z => z.NameHash == gone.NameHash);
        Assert.Empty(silent.Rules);
        Assert.Equal(Vector3.Zero, silent.Activation.Size);
        var zoneList = export.Lists.Single(l => l.Type == AudioItemList.ZoneListType);
        Assert.Equal(AudioItemList.WorldZones, zoneList.NameHash);
        Assert.Equal([added.NameHash], zoneList.Items);
        var emitterList = export.Lists.Single(l => l.Type == AudioItemList.EmitterListType);
        Assert.Equal(0x6DA826C9u, emitterList.NameHash); // Ambient_Emitter_List_01, as in the game's files.
        Assert.Equal([addedEmitter.NameHash], emitterList.Items);

        // The file holds them as written.
        var bytes = NodeRunner.Data.Native.Audio.GameDataWriter.Write(new GameDataContent([], [])
            { AmbientZones = export.Zones, StaticEmitters = export.Emitters, Lists = export.Lists });
        var read = new NodeRunner.Data.Native.Audio.GameDataReader().Read(bytes, "test.dat151.rel");
        Assert.Equal(3, read.AmbientZones.Count);
        Assert.Equal(changed.Positioning.Centre, read.AmbientZones.Single(z => z.NameHash == game.NameHash).Positioning.Centre);
        Assert.Equal(2, read.Lists.Count);
    }

    [Fact]
    public void Checks_find_silent_zones_and_sources_heard_nowhere()
    {
        var edits = new AudioEdits();
        var silent = Box(Vector3.Zero, new Vector3(4, 4, 4)) with { Rules = [], DirectionalAmbiences = [], WindSounds = 0 };
        var deaf = Emitter() with { MinDistance = 10f, MaxDistance = 5f };
        edits.Set(new AudioItemRef(AudioItemKind.Zone, silent.NameHash), new AudioState(silent, null, false));
        edits.Set(new AudioItemRef(AudioItemKind.Emitter, deaf.NameHash), new AudioState(null, deaf, false));

        var issues = AudioZoneExport.Check(edits);

        Assert.Contains(issues, i => i.Problem == AudioZoneExport.Problem.NoSound && i.Item.Name == silent.NameHash);
        Assert.Contains(issues, i => i.Problem == AudioZoneExport.Problem.BadRange && i.Item.Name == deaf.NameHash);
        Assert.Equal(2, issues.Count);
    }
}
