using System.Numerics;
using NodeRunner.Data.Audio;
using NodeRunner.Data.Hashing;

namespace NodeRunner.Editor;

// What a resource's game data file carries for the project's ambient zones and static emitters. An item of the same name
// as the game's one replaces it (the file loaded last wins); lists of the same name add up, so the lists only name the
// added items (the game's lists already name the others). A deleted game item cannot be taken out of the game's lists:
// it is replaced by a silent copy (no sound, no size).
public static class AudioZoneExport
{
    // The emitter list the game always has: the game reads every file's list of that name.
    public static readonly uint EmitterList = Joaat.Hash("Ambient_Emitter_List_01");

    public sealed record Content(IReadOnlyList<AmbientZone> Zones, IReadOnlyList<StaticEmitter> Emitters, IReadOnlyList<AudioItemList> Lists)
    {
        public bool IsEmpty => Zones.Count == 0 && Emitters.Count == 0;
    }

    public static Content Build(AudioEdits edits, AudioGameData? game)
    {
        var zones = new List<AmbientZone>();
        var emitters = new List<StaticEmitter>();
        var addedZones = new List<uint>();
        var addedEmitters = new List<uint>();
        foreach (var zone in edits.Zones.Values.OrderBy(z => z.NameHash))
        {
            if (edits.IsDeleted(new AudioItemRef(AudioItemKind.Zone, zone.NameHash)))
                continue;
            zones.Add(zone);
            if (game?.Zone(zone.NameHash) is null)
                addedZones.Add(zone.NameHash);
        }
        foreach (var emitter in edits.Emitters.Values.OrderBy(e => e.NameHash))
        {
            if (edits.IsDeleted(new AudioItemRef(AudioItemKind.Emitter, emitter.NameHash)))
                continue;
            emitters.Add(emitter);
            if (game?.Emitter(emitter.NameHash) is null)
                addedEmitters.Add(emitter.NameHash);
        }
        foreach (var item in edits.Deleted.OrderBy(d => d.Kind).ThenBy(d => d.Name))
        {
            if (item.Kind == AudioItemKind.Zone && game?.Zone(item.Name) is { } zone)
                zones.Add(Silenced(zone));
            else if (item.Kind == AudioItemKind.Emitter && game?.Emitter(item.Name) is { } emitter)
                emitters.Add(Silenced(emitter));
        }
        var lists = new List<AudioItemList>();
        if (addedZones.Count > 0)
            lists.Add(new AudioItemList(AudioItemList.WorldZones, AudioItemList.ZoneListType, addedZones, ""));
        if (addedEmitters.Count > 0)
            lists.Add(new AudioItemList(EmitterList, AudioItemList.EmitterListType, addedEmitters, ""));
        return new Content(zones, emitters, lists);
    }

    public static AmbientZone Silenced(AmbientZone zone) => zone with
    {
        Shape = AudioZoneShape.Box,
        Activation = zone.Activation with { Size = Vector3.Zero },
        Positioning = zone.Positioning with { Size = Vector3.Zero },
        RulesToPlay = 0,
        Rules = [],
        DirectionalAmbiences = [],
        WindSounds = 0,
    };

    public static StaticEmitter Silenced(StaticEmitter emitter) =>
        emitter with { MinDistance = 0f, MaxDistance = 0f, Volume = -10000 };

    // ---- Checks before the export ----

    public enum Problem
    {
        NoSound,       // An added or changed zone that plays nothing.
        BadRange,      // A source heard nowhere: its far distance is not beyond the near one.
        OffMap,        // Far outside the map.
        Tiny,          // A zone smaller than a metre: the player hardly ever stands in it.
    }

    public sealed record Issue(Problem Problem, AudioItemRef Item, Vector3 Position);

    private const float MapExtent = 9000f;

    public static List<Issue> Check(AudioEdits edits)
    {
        var issues = new List<Issue>();
        foreach (var zone in edits.Zones.Values.OrderBy(z => z.NameHash))
        {
            var item = new AudioItemRef(AudioItemKind.Zone, zone.NameHash);
            if (edits.IsDeleted(item))
                continue;
            var centre = zone.Positioning.Centre;
            if (zone.Rules.Count == 0 && zone.DirectionalAmbiences.Count == 0 && zone.WindSounds == 0)
                issues.Add(new Issue(Problem.NoSound, item, centre));
            if (OffMap(centre))
                issues.Add(new Issue(Problem.OffMap, item, centre));
            else if (zone.Shape != AudioZoneShape.Line && (zone.Shape == AudioZoneShape.Sphere
                ? zone.Activation.Size.X < 1f
                : Math.Min(zone.Activation.Size.X, Math.Min(zone.Activation.Size.Y, zone.Activation.Size.Z)) < 1f))
                issues.Add(new Issue(Problem.Tiny, item, centre));
        }
        foreach (var emitter in edits.Emitters.Values.OrderBy(e => e.NameHash))
        {
            var item = new AudioItemRef(AudioItemKind.Emitter, emitter.NameHash);
            if (edits.IsDeleted(item))
                continue;
            if (emitter.MaxDistance <= emitter.MinDistance)
                issues.Add(new Issue(Problem.BadRange, item, emitter.Position));
            if (OffMap(emitter.Position))
                issues.Add(new Issue(Problem.OffMap, item, emitter.Position));
        }
        return issues;
    }

    private static bool OffMap(Vector3 p) => MathF.Abs(p.X) > MapExtent || MathF.Abs(p.Y) > MapExtent || p.Z < -500f || p.Z > 3000f;
}
