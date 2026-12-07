using System.Buffers.Binary;
using System.Numerics;
using NodeRunner.Data.Audio;

namespace NodeRunner.Data.Native.Audio;

// Writes a game data file (.dat151.rel) laid out like the game's files: rooms, interiors, ambient zones, static emitters
// then lists, an empty name table, the index sorted as the game sorts it, then the offsets of the fields that name other
// items (room list of an interior, ambient zone of a room), and no wave pack.
public static class GameDataWriter
{
    public static byte[] Write(IReadOnlyList<InteriorAudioSettings> interiors, IReadOnlyList<RoomAudioSettings> rooms) =>
        Write(new GameDataContent(interiors, rooms));

    public static byte[] Write(GameDataContent content)
    {
        var interiors = content.Interiors;
        var rooms = content.Rooms;
        var data = new List<byte>(new byte[4]);
        var index = new List<(uint Name, int Offset, int Length)>();
        var references = new List<int>();

        foreach (var room in rooms)
        {
            int at = data.Count;
            var item = new byte[GameDataReader.RoomLength];
            item[0] = GameDataReader.RoomType;
            Put(item, 4, room.Flags);
            Put(item, 8, room.RoomName);
            Put(item, 12, room.AmbientZone);
            Put(item, 16, room.InteriorType);
            Put(item, 20, room.ReverbSmall);
            Put(item, 24, room.ReverbMedium);
            Put(item, 28, room.ReverbLarge);
            Put(item, 32, room.RoomTone);
            Put(item, 36, room.RainType);
            Put(item, 40, room.ExteriorAudibility);
            Put(item, 44, room.RoomOcclusionDamping);
            Put(item, 48, room.NonMarkedPortalOcclusion);
            Put(item, 52, room.DistanceFromPortalForOcclusion);
            Put(item, 56, room.DistanceFromPortalFadeDistance);
            Put(item, 60, room.WeaponMetrics);
            Put(item, 64, room.WallaSoundSet);
            data.AddRange(item);
            index.Add((room.NameHash, at, item.Length));
            references.Add(at + 12);
        }
        foreach (var interior in interiors)
        {
            int at = data.Count;
            var item = new byte[20 + interior.Rooms.Count * 4];
            item[0] = GameDataReader.InteriorType;
            Put(item, 4, interior.Flags);
            Put(item, 8, interior.WallaSoundSet);
            Put(item, 12, interior.Reflections);
            Put(item, 16, (uint)interior.Rooms.Count);
            for (int r = 0; r < interior.Rooms.Count; r++)
            {
                Put(item, 20 + r * 4, interior.Rooms[r]);
                references.Add(at + 20 + r * 4);
            }
            data.AddRange(item);
            index.Add((interior.NameHash, at, item.Length));
        }
        foreach (var zone in content.AmbientZones)
            Append(data, index, zone.NameHash, ZoneItem(zone));
        foreach (var emitter in content.StaticEmitters)
            Append(data, index, emitter.NameHash, EmitterItem(emitter));
        foreach (var list in content.Lists)
            Append(data, index, list.NameHash, ListItem(list));

        var file = new List<byte>(data.Count + index.Count * 12 + references.Count * 4 + 32);
        Add(file, GameDataReader.GameDataType);
        Add(file, data.Count);
        file.AddRange(data);
        Add(file, 4);
        Add(file, 0);
        Add(file, index.Count);
        foreach (var (name, offset, length) in index.OrderBy(i => BitOperations.RotateRight(i.Name, 8)))
        {
            Add(file, (int)name);
            Add(file, offset);
            Add(file, length);
        }
        Add(file, references.Count);
        foreach (int offset in references)
            Add(file, 8 + offset); // From the start of the file.
        Add(file, 0);
        return file.ToArray();
    }

    private static void Append(List<byte> data, List<(uint, int, int)> index, uint name, byte[] item)
    {
        index.Add((name, data.Count, item.Length));
        data.AddRange(item);
    }

    // Item 37, from its stored bytes: the fields read by GameDataReader are written over them, the rule and directional
    // ambience lists rebuilt, and whatever followed them in the stored item kept.
    public static byte[] ZoneItem(AmbientZone zone)
    {
        const int fixedLength = GameDataReader.AmbientZoneLength;
        var raw = zone.Raw;
        int oldRules = raw.Length >= fixedLength ? raw[230] : 0;
        int oldTail = fixedLength + oldRules * 4;
        bool hasTail = raw.Length >= oldTail + 4;
        int oldEnd = hasTail ? Math.Min(raw.Length, oldTail + 4 + raw[oldTail] * 8) : raw.Length;

        var item = new byte[fixedLength + zone.Rules.Count * 4 + 4 + zone.DirectionalAmbiences.Count * 8
            + Math.Max(0, raw.Length - oldEnd)];
        raw.AsSpan(0, Math.Min(raw.Length, fixedLength)).CopyTo(item);
        item[0] = GameDataReader.AmbientZoneType;
        item[1] = item[2] = item[3] = 0; // Name table offset: no name table.
        Put(item, 4, zone.Flags);
        item[8] = (byte)zone.Shape;
        PutVolume(item, 16, zone.Activation);
        PutVolume(item, 96, zone.Positioning);
        Put(item, 176, zone.BuiltUpFactor);
        Put(item, 180, zone.MinPedDensity);
        Put(item, 184, zone.MaxPedDensity);
        Put(item, 204, zone.WindSounds);
        Put(item, 208, zone.EnvironmentRule);
        Put(item, 212, zone.AudioScene);
        Put(item, 220, zone.PedWalla);
        item[228] = (byte)Math.Clamp(zone.RulesToPlay, 0, 255);
        item[230] = (byte)zone.Rules.Count;
        int at = fixedLength;
        foreach (uint rule in zone.Rules)
        {
            Put(item, at, rule);
            at += 4;
        }
        if (hasTail)
            raw.AsSpan(oldTail, 4).CopyTo(item.AsSpan(at));
        item[at] = (byte)zone.DirectionalAmbiences.Count;
        at += 4;
        foreach (var ambience in zone.DirectionalAmbiences)
        {
            Put(item, at, ambience.Sound);
            Put(item, at + 4, ambience.Volume);
            at += 8;
        }
        if (raw.Length > oldEnd)
            raw.AsSpan(oldEnd).CopyTo(item.AsSpan(at));
        return item;
    }

    // Item 6, from its stored bytes, the fields read by GameDataReader written over them.
    public static byte[] EmitterItem(StaticEmitter emitter)
    {
        var item = new byte[Math.Max(GameDataReader.StaticEmitterLength, emitter.Raw.Length)];
        emitter.Raw.CopyTo(item, 0);
        item[0] = GameDataReader.StaticEmitterType;
        item[1] = item[2] = item[3] = 0;
        Put(item, 4, emitter.Flags);
        Put(item, 8, emitter.ChildSound);
        Put(item, 12, emitter.RadioStation);
        Put(item, 16, emitter.Position);
        Put(item, 28, emitter.MinDistance);
        Put(item, 32, emitter.MaxDistance);
        Put(item, 36, (uint)emitter.Volume);
        Put(item, 48, emitter.Interior);
        Put(item, 52, emitter.Room);
        PutMinutes(item, 80, emitter.StartMinutes);
        PutMinutes(item, 82, emitter.EndMinutes);
        return item;
    }

    public static byte[] ListItem(AudioItemList list)
    {
        var item = new byte[8 + list.Items.Count * 4];
        item[0] = list.Type;
        Put(item, 4, (uint)list.Items.Count);
        for (int i = 0; i < list.Items.Count; i++)
            Put(item, 8 + i * 4, list.Items[i]);
        return item;
    }

    // Centre, size, then the angle around Z in whole degrees at +64 (the game writes 360 as well as 0).
    private static void PutVolume(byte[] item, int at, AudioZoneVolume volume)
    {
        Put(item, at, volume.Centre);
        Put(item, at + 16, volume.Size);
        int degrees = (int)MathF.Round(volume.RotationDegrees);
        if (degrees is < 0 or > 360)
            degrees = (degrees % 360 + 360) % 360;
        BinaryPrimitives.WriteUInt16LittleEndian(item.AsSpan(at + 64), (ushort)degrees);
    }

    private static void PutMinutes(byte[] item, int at, int minutes) =>
        BinaryPrimitives.WriteUInt16LittleEndian(item.AsSpan(at), (ushort)Math.Clamp(minutes, 0, ushort.MaxValue));

    private static void Put(byte[] item, int at, Vector3 value)
    {
        Put(item, at, value.X);
        Put(item, at + 4, value.Y);
        Put(item, at + 8, value.Z);
    }

    private static void Put(byte[] item, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(item.AsSpan(at), value);

    private static void Put(byte[] item, int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(item.AsSpan(at), value);

    private static void Add(List<byte> bytes, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        bytes.AddRange(buffer);
    }
}
