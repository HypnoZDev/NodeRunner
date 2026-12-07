using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.Audio;

public enum AudioItemKind
{
    Zone,
    Emitter,
}

// An ambient zone or a static emitter, by the name hash of its game data item.
public readonly record struct AudioItemRef(AudioItemKind Kind, uint Name);

// How the project has an audio item. Zone / Emitter: its new values (null: the game's). Deleted: a game item taken out.
public readonly record struct AudioState(AmbientZone? Zone, StaticEmitter? Emitter, bool Deleted)
{
    public static readonly AudioState Unchanged = new(null, null, false);

    public bool Equals(AudioState other) =>
        Deleted == other.Deleted && AudioEdits.Same(Zone, other.Zone) && AudioEdits.Same(Emitter, other.Emitter);

    public override int GetHashCode() => HashCode.Combine(Deleted, Zone?.NameHash, Emitter?.NameHash);
}

// The audio changes of a project: ambient zones and static emitters of the game data given new values, added or
// deleted. Saved next to the project (zones-audio.json); the export writes them into the resource's game data file.
public sealed class AudioEdits
{
    public const string FileName = "zones-audio.json";

    private const int Format = 1;

    private readonly Dictionary<uint, AmbientZone> _zones = [];
    private readonly Dictionary<uint, StaticEmitter> _emitters = [];
    private readonly HashSet<AudioItemRef> _deleted = [];

    // Incremented on every change (the zones shown and the savers compare it).
    public int Revision { get; private set; }

    public bool IsEmpty => _zones.Count == 0 && _emitters.Count == 0 && _deleted.Count == 0;

    public int Count => _zones.Count + _emitters.Count + _deleted.Count;

    public IReadOnlyDictionary<uint, AmbientZone> Zones => _zones;

    public IReadOnlyDictionary<uint, StaticEmitter> Emitters => _emitters;

    public IReadOnlyCollection<AudioItemRef> Deleted => _deleted;

    public bool IsChanged(AudioItemRef item) =>
        item.Kind == AudioItemKind.Zone ? _zones.ContainsKey(item.Name) : _emitters.ContainsKey(item.Name);

    public bool IsDeleted(AudioItemRef item) => _deleted.Contains(item);

    public AudioState StateOf(AudioItemRef item) => new(
        item.Kind == AudioItemKind.Zone ? _zones.GetValueOrDefault(item.Name) : null,
        item.Kind == AudioItemKind.Emitter ? _emitters.GetValueOrDefault(item.Name) : null,
        _deleted.Contains(item));

    public void Set(AudioItemRef item, AudioState state)
    {
        if (StateOf(item).Equals(state))
            return;
        if (item.Kind == AudioItemKind.Zone)
        {
            if (state.Zone is { } zone)
                _zones[item.Name] = zone;
            else
                _zones.Remove(item.Name);
        }
        else if (state.Emitter is { } emitter)
            _emitters[item.Name] = emitter;
        else
            _emitters.Remove(item.Name);
        if (state.Deleted)
            _deleted.Add(item);
        else
            _deleted.Remove(item);
        Revision++;
    }

    // The game's zones with the project's changes: changed ones replaced, deleted ones left out, added ones at the end.
    public List<AmbientZone> Apply(IReadOnlyList<AmbientZone> game)
    {
        var shown = new List<AmbientZone>(game.Count + _zones.Count);
        var seen = new HashSet<uint>();
        foreach (var zone in game)
        {
            seen.Add(zone.NameHash);
            if (!_deleted.Contains(new AudioItemRef(AudioItemKind.Zone, zone.NameHash)))
                shown.Add(_zones.GetValueOrDefault(zone.NameHash) ?? zone);
        }
        shown.AddRange(_zones.Values.Where(z => !seen.Contains(z.NameHash)).OrderBy(z => z.NameHash));
        return shown;
    }

    public List<StaticEmitter> Apply(IReadOnlyList<StaticEmitter> game)
    {
        var shown = new List<StaticEmitter>(game.Count + _emitters.Count);
        var seen = new HashSet<uint>();
        foreach (var emitter in game)
        {
            seen.Add(emitter.NameHash);
            if (!_deleted.Contains(new AudioItemRef(AudioItemKind.Emitter, emitter.NameHash)))
                shown.Add(_emitters.GetValueOrDefault(emitter.NameHash) ?? emitter);
        }
        shown.AddRange(_emitters.Values.Where(e => !seen.Contains(e.NameHash)).OrderBy(e => e.NameHash));
        return shown;
    }

    // Same values (the records hold lists and stored bytes, compared by content here).
    public static bool Same(AmbientZone? a, AmbientZone? b) =>
        ReferenceEquals(a, b) || a is not null && b is not null
        && a with { Rules = b.Rules, DirectionalAmbiences = b.DirectionalAmbiences, Raw = b.Raw } == b
        && a.Rules.SequenceEqual(b.Rules) && a.DirectionalAmbiences.SequenceEqual(b.DirectionalAmbiences)
        && a.Raw.AsSpan().SequenceEqual(b.Raw);

    public static bool Same(StaticEmitter? a, StaticEmitter? b) =>
        ReferenceEquals(a, b) || a is not null && b is not null && a with { Raw = b.Raw } == b && a.Raw.AsSpan().SequenceEqual(b.Raw);

    // ---- zones-audio.json ----

    private sealed record SavedVolume(float[] Centre, float[] Size, float Rotation);

    private sealed record SavedZone(uint Name, string File, uint Flags, int Shape, SavedVolume Activation, SavedVolume Positioning,
        float BuiltUp, float MinPedDensity, float MaxPedDensity, uint Wind, uint EnvironmentRule, uint AudioScene, uint PedWalla,
        int RulesToPlay, uint[] Rules, uint[] DirectionalSounds, float[] DirectionalVolumes, byte[] Raw);

    private sealed record SavedEmitter(uint Name, string File, uint Flags, uint Sound, uint Radio, float[] Position, float MinDistance,
        float MaxDistance, int Volume, uint Interior, uint Room, int StartMinutes, int EndMinutes, byte[] Raw);

    private sealed record SavedRef(string Kind, uint Name);

    private sealed record SavedEdits(int Format, List<SavedZone>? Zones, List<SavedEmitter>? Emitters, List<SavedRef>? Deleted = null);

    private static float[] Floats(Vector3 v) => [v.X, v.Y, v.Z];

    private static Vector3 Vector(float[]? f) => f is { Length: 3 } ? new Vector3(f[0], f[1], f[2]) : Vector3.Zero;

    private static SavedVolume Saved(AudioZoneVolume v) => new(Floats(v.Centre), Floats(v.Size), v.RotationDegrees);

    private static AudioZoneVolume Volume(SavedVolume? v) =>
        v is null ? default : new AudioZoneVolume(Vector(v.Centre), Vector(v.Size), v.Rotation);

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format,
        _zones.Values.OrderBy(z => z.NameHash).Select(z => new SavedZone(z.NameHash, z.File, z.Flags, (int)z.Shape, Saved(z.Activation),
            Saved(z.Positioning), z.BuiltUpFactor, z.MinPedDensity, z.MaxPedDensity, z.WindSounds, z.EnvironmentRule, z.AudioScene,
            z.PedWalla, z.RulesToPlay, [.. z.Rules], [.. z.DirectionalAmbiences.Select(d => d.Sound)],
            [.. z.DirectionalAmbiences.Select(d => d.Volume)], z.Raw)).ToList(),
        _emitters.Values.OrderBy(e => e.NameHash).Select(e => new SavedEmitter(e.NameHash, e.File, e.Flags, e.ChildSound, e.RadioStation,
            Floats(e.Position), e.MinDistance, e.MaxDistance, e.Volume, e.Interior, e.Room, e.StartMinutes, e.EndMinutes, e.Raw)).ToList(),
        _deleted.Count == 0 ? null : _deleted.OrderBy(d => d.Kind).ThenBy(d => d.Name).Select(d => new SavedRef(d.Kind.ToString(), d.Name)).ToList()),
        new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    public static AudioEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new AudioEdits();
        foreach (var z in saved.Zones ?? [])
        {
            var sounds = z.DirectionalSounds ?? [];
            var volumes = z.DirectionalVolumes ?? [];
            edits._zones[z.Name] = new AmbientZone(z.Name, z.Flags, (AudioZoneShape)z.Shape, Volume(z.Activation), Volume(z.Positioning),
                z.BuiltUp, z.MinPedDensity, z.MaxPedDensity, z.Wind, z.EnvironmentRule, z.AudioScene, z.PedWalla, z.RulesToPlay,
                z.Rules ?? [], [.. sounds.Select((s, i) => new DirectionalAmbience(s, i < volumes.Length ? volumes[i] : 1f))], z.File ?? "")
            { Raw = z.Raw ?? [] };
        }
        foreach (var e in saved.Emitters ?? [])
            edits._emitters[e.Name] = new StaticEmitter(e.Name, e.Flags, e.Sound, e.Radio, Vector(e.Position), e.MinDistance, e.MaxDistance,
                e.Volume, e.Interior, e.Room, e.StartMinutes, e.EndMinutes, e.File ?? "") { Raw = e.Raw ?? [] };
        foreach (var d in saved.Deleted ?? [])
        {
            if (!Enum.TryParse<AudioItemKind>(d.Kind, out var kind))
                throw new InvalidDataException($"{FileName} : élément inconnu ({d.Kind}).");
            edits._deleted.Add(new AudioItemRef(kind, d.Name));
        }
        return edits;
    }
}
