using System.Numerics;
using System.Text.RegularExpressions;
using NodeRunner.Data.Hashing;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// An object placed by a place's sector file: its model (by name hash, found in the place's ".wvd" files), its name and
// its placement, turned Z-up like the models. A building already modelled where it stands has no move. A variant is
// another state of a building the story swaps in (boarded up, burnt down), standing where its usual state stands. A
// prop is a shared model (a fragment), found by its name.
public readonly record struct RdrPlacement(uint ModelHash, string Name, Matrix4x4 Transform, Vector3 SphereCenter, float SphereRadius,
    bool Variant = false, bool Prop = false);

// A lamp of a place (oil lamp, torch, fire, chandelier, candle), Z-up: its colour, how far it reaches (metres) and how
// strong it is; lit at night only unless always on.
public readonly record struct RdrLight(Vector3 Position, Vector3 Color, float Reach, float Intensity, bool AlwaysOn);

// Sector file of a place (".wsi"): among much else, one record of 0xE0 bytes per placed object, starting with the same
// type identifier: matrix at 0x40 (three axes then the position, each row ending with the 0x7F800001 marker), bounding
// sphere at 0x80, model name hash at 0xA0, name at 0xB8. Records come in groups (a building, its props), each a block
// starting with its own identifier: name at 0x08, box at 0x24 (min, then max at 0x10), records array at 0xFC, count at
// 0x100. A group of props also lists shared props (chairs, barrels, lanterns: fragments of "fragments.rpf") at 0xD4,
// count at 0xD8, in entries of 0x30 bytes: name, three angles as half floats at 0x08, position at 0x10.
public static partial class RdrSector
{
    private const uint RecordType = 0x01913300, GroupType = 0x01909C38;
    private const int RecordSize = 0xE0, RecordMatrix = 0x40, RecordSphere = 0x80, RecordModel = 0xA0, RecordName = 0xB8;
    private const int GroupName = 0x08, GroupBox = 0x24, GroupProps = 0xD4, GroupPropCount = 0xD8, GroupRecords = 0xFC, GroupCount = 0x100,
        GroupSize = 0x104;
    private const int LightSize = 0xA0, LightPoint = 0x10, LightColor = 0x28, LightFlags = 0x60, LightReach = 0x64, LightIntensity = 0x68,
        LightName = 0x88;
    private const uint LightMarker = 0x7FC00001, LampFlag = 0x4, DayFlag = 0x1;
    private const int PropSize = 0x30, PropName = 0x00, PropAngles = 0x08, PropPosition = 0x10;
    private const uint RowMarker = 0x7F800001;
    // Share of each box two groups must have in common to be states of one building.
    private const float SameSpot = 0.9f;

    // Game axes (Y-up, row vectors) to NodeRunner's (Z-up), and back.
    private static readonly Matrix4x4 ToZUp = new(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1);
    private static readonly Matrix4x4 FromZUp = Matrix4x4.Transpose(ToZUp);

    public static List<RdrPlacement> Read(Resource res)
    {
        var placements = new List<RdrPlacement>();
        var data = res.Data;
        var groups = ReadGroups(res);
        var variants = new HashSet<int>();
        foreach (var group in groups.Where(g => g.Variant))
        {
            for (int k = 0; k < group.RecordCount; k++)
                variants.Add(group.Records + k * RecordSize);
        }
        for (int at = 0; at + RecordSize <= data.Length; at += 16)
        {
            if (res.UInt(at) != RecordType || !IsRecord(res, at))
                continue;
            int m = at + RecordMatrix;
            var game = new Matrix4x4(
                res.Float(m), res.Float(m + 4), res.Float(m + 8), 0f,
                res.Float(m + 16), res.Float(m + 20), res.Float(m + 24), 0f,
                res.Float(m + 32), res.Float(m + 36), res.Float(m + 40), 0f,
                res.Float(m + 48), res.Float(m + 52), res.Float(m + 56), 1f);
            var center = res.Vector(at + RecordSphere);
            placements.Add(new RdrPlacement(res.UInt(at + RecordModel), res.String(res.Pointer(at + RecordName)) ?? "",
                FromZUp * game * ToZUp, RdrDrawables.ToZUp(center), res.Float(at + RecordSphere + 12), variants.Contains(at)));
            at += RecordSize - 16;
        }
        foreach (var group in groups)
        {
            for (int k = 0; k < group.PropCount; k++)
            {
                int at = group.Props + k * PropSize;
                if (at + PropSize > data.Length || res.String(res.Pointer(at + PropName)) is not { Length: > 0 } name)
                    continue;
                // Angles around the game's X, then Y (vertical), then Z axes.
                var game = Matrix4x4.CreateRotationX(Half(res, at + PropAngles)) * Matrix4x4.CreateRotationY(Half(res, at + PropAngles + 2))
                    * Matrix4x4.CreateRotationZ(Half(res, at + PropAngles + 4)) * Matrix4x4.CreateTranslation(res.Vector(at + PropPosition));
                var transform = FromZUp * game * ToZUp;
                placements.Add(new RdrPlacement(Joaat.Hash(name), name, transform, transform.Translation, 0f, group.Variant, Prop: true));
            }
        }
        return placements;
    }

    // Lights are records of 0xA0 bytes: position at 0x00 (ending with 0x7FC00001), a point at 0x10 (ending with
    // 0x7F800001), colour as half floats at 0x28, flags at 0x60, reach at 0x64, intensity at 0x68, name at 0x88 (the
    // light's shape in the scene the place was made in, "..._light_lamp_oil_012Shape"). Lamps have flag 0x4, lit by day
    // too with 0x1; the others light the cutscenes filmed there.
    public static List<RdrLight> ReadLights(Resource res)
    {
        var lights = new List<RdrLight>();
        for (int at = 0; at + LightSize <= res.Data.Length; at += 16)
        {
            if (res.UInt(at + 12) != LightMarker || res.UInt(at + LightPoint + 12) != RowMarker)
                continue;
            uint flags = res.UInt(at + LightFlags);
            float reach = res.Float(at + LightReach), intensity = res.Float(at + LightIntensity);
            if ((flags & LampFlag) == 0 || !(reach is > 0f and <= 200f) || !(intensity is > 0f and <= 100f)
                || res.String(res.Pointer(at + LightName)) is not { } name || !name.EndsWith("Shape", StringComparison.Ordinal))
                continue;
            var color = new Vector3(Half(res, at + LightColor), Half(res, at + LightColor + 2), Half(res, at + LightColor + 4));
            lights.Add(new RdrLight(RdrDrawables.ToZUp(res.Vector(at)), Vector3.Clamp(color, Vector3.Zero, new Vector3(4f)), reach, intensity,
                (flags & DayFlag) != 0));
            at += LightSize - 16;
        }
        return lights;
    }

    private static float Half(Resource res, int at) => (float)BitConverter.UInt16BitsToHalf(res.UShort(at));

    // The groups of the sector. A group is another state of a group of the same name but a lower number, standing on
    // the same ground (beh_house02x, the boarded-up house, over beh_house01x) or sharing props at the very same spot
    // (rwf_barn01xprops02x): the lowest number is the usual state.
    private static List<Group> ReadGroups(Resource res)
    {
        var groups = new List<Group>();
        for (int at = 0; at + GroupSize <= res.Data.Length; at += 16)
        {
            if (res.UInt(at) != GroupType)
                continue;
            int box = res.Pointer(at + GroupBox), props = res.Pointer(at + GroupProps), records = res.Pointer(at + GroupRecords);
            var match = res.String(res.Pointer(at + GroupName)) is { } name ? Numbered().Match(name) : Match.Empty;
            var (a, b) = box >= 0 ? (res.Vector(box), res.Vector(box + 16)) : (Vector3.Zero, Vector3.Zero);
            int propCount = props >= 0 ? res.UShort(at + GroupPropCount) : 0;
            var spots = new HashSet<(uint, Vector3)>();
            for (int k = 0; k < propCount; k++)
            {
                int prop = props + k * PropSize;
                spots.Add((Joaat.Hash(res.String(res.Pointer(prop + PropName)) ?? ""), res.Vector(prop + PropPosition)));
            }
            groups.Add(new Group(res.String(res.Pointer(at + GroupName)) ?? "",
                match.Success ? match.Groups[1].Value.ToLowerInvariant() + match.Groups[3].Value.ToLowerInvariant() : null,
                match.Success ? int.Parse(match.Groups[2].Value) : 0, box >= 0, Vector3.Min(a, b), Vector3.Max(a, b),
                records, records >= 0 ? res.UShort(at + GroupCount) : 0, props, propCount, spots));
        }
        foreach (var group in groups)
        {
            group.Variant = group.Stem is not null && groups.Any(other => other.Stem == group.Stem && other.Number < group.Number
                && (group.HasBox && other.HasBox && SameGround(group.Min, group.Max, other.Min, other.Max) || group.Spots.Overlaps(other.Spots)));
        }
        // The props of a state go with it (beh_house02props01x with beh_house02x).
        var states = groups.Where(g => g.Variant).Select(g => g.Name.TrimEnd('x', 'X')).ToList();
        foreach (var group in groups)
        {
            group.Variant |= states.Any(state => group.Name.StartsWith(state, StringComparison.OrdinalIgnoreCase)
                && group.Name.AsSpan(state.Length).TrimStart('x').StartsWith("props", StringComparison.OrdinalIgnoreCase));
        }
        return groups;
    }

    private sealed record Group(string Name, string? Stem, int Number, bool HasBox, Vector3 Min, Vector3 Max, int Records,
        int RecordCount, int Props, int PropCount, HashSet<(uint Name, Vector3 Position)> Spots)
    {
        public bool Variant { get; set; }
    }

    // Two boxes (game axes, Y up) covering mostly the same ground.
    private static bool SameGround(Vector3 minA, Vector3 maxA, Vector3 minB, Vector3 maxB)
    {
        var common = Vector3.Max(Vector3.Zero, Vector3.Min(maxA, maxB) - Vector3.Max(minA, minB));
        float shared = common.X * common.Z;
        return shared >= SameSpot * (maxA.X - minA.X) * (maxA.Z - minA.Z) && shared >= SameSpot * (maxB.X - minB.X) * (maxB.Z - minB.Z)
            && shared > 0;
    }

    [GeneratedRegex(@"^(.*?)(\d+)(x?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Numbered();

    // The matrix rows end with their marker and the model has a hash.
    private static bool IsRecord(Resource res, int at)
    {
        for (int row = 0; row < 4; row++)
        {
            if (res.UInt(at + RecordMatrix + row * 16 + 12) != RowMarker)
                return false;
        }
        return res.UInt(at + RecordModel) != 0;
    }
}
