using System.Numerics;

namespace NodeRunner.Data.Audio;

public enum AudioZoneShape : byte
{
    Box = 0,
    Sphere = 1,
    Line = 2,
}

// Where an ambient zone applies. Box: centre, size, turned by RotationDegrees around Z. Sphere: radius = Size.X.
// Line: from Centre to Size (the game stores the second end in the size field).
public readonly record struct AudioZoneVolume(Vector3 Centre, Vector3 Size, float RotationDegrees);

// A sound the ambient zone plays in its direction (wind in the trees, distant traffic...).
public readonly record struct DirectionalAmbience(uint Sound, float Volume);

// Ambient zone (game data item 37): the area where its ambient rules play (birds, city noise, water...).
// Activation: where the zone starts playing; Positioning: where its sounds are placed.
// Raw: the item as stored, so that the fields not read here are written back unchanged.
public sealed record AmbientZone(uint NameHash, uint Flags, AudioZoneShape Shape, AudioZoneVolume Activation,
    AudioZoneVolume Positioning, float BuiltUpFactor, float MinPedDensity, float MaxPedDensity, uint WindSounds,
    uint EnvironmentRule, uint AudioScene, uint PedWalla, int RulesToPlay, IReadOnlyList<uint> Rules,
    IReadOnlyList<DirectionalAmbience> DirectionalAmbiences, string File)
{
    public byte[] Raw { get; init; } = [];
}

// Static emitter (game data item 6): a sound or a radio placed at a fixed point (bars, shops, alarms, fans...).
// Volume in hundredths of a decibel; times in minutes after midnight (both 0: always).
public sealed record StaticEmitter(uint NameHash, uint Flags, uint ChildSound, uint RadioStation, Vector3 Position,
    float MinDistance, float MaxDistance, int Volume, uint Interior, uint Room, int StartMinutes, int EndMinutes,
    string File)
{
    public byte[] Raw { get; init; } = [];
}

// A list of ambient zones (item 39) or static emitters (item 32). The game reads the lists named so in every game data
// file: a pack adds its own zones by shipping a list of the same name.
public sealed record AudioItemList(uint NameHash, byte Type, IReadOnlyList<uint> Items, string File)
{
    public const byte ZoneListType = 39;
    public const byte EmitterListType = 32;

    // The list of the world's ambient zones and the one of the static emitters, as named in the game's files.
    public const uint WorldZones = 0x8B802028;
    public const uint WorldEmitters = 0xC6525808;
}

// Ambient rule (game data item 38): a sound an ambient zone plays now and then around the player. Times in minutes
// after midnight (both 0: always).
public sealed record AmbientRule(uint NameHash, uint ChildSound, float Weight, float MinDistance, float MaxDistance,
    int StartMinutes, int EndMinutes, string File);
