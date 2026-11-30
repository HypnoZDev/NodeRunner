using System.Numerics;
using System.Text.RegularExpressions;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// An object placed by a place's sector file: its model (by name hash, found in the place's ".wvd" files), its name and
// its placement, turned Z-up like the models. A building already modelled where it stands has no move. A variant is
// another state of a building the story swaps in (boarded up, burnt down), standing where its usual state stands.
public readonly record struct RdrPlacement(uint ModelHash, string Name, Matrix4x4 Transform, Vector3 SphereCenter, float SphereRadius,
    bool Variant = false);

// Sector file of a place (".wsi"): among much else, one record of 0xE0 bytes per placed object, starting with the same
// type identifier: matrix at 0x40 (three axes then the position, each row ending with the 0x7F800001 marker), bounding
// sphere at 0x80, model name hash at 0xA0, name at 0xB8. Records come in groups (a building, its props), each a block
// starting with its own identifier: name at 0x08, box at 0x24 (min, then max at 0x10), records array at 0xFC, count at
// 0x100.
public static partial class RdrSector
{
    private const uint RecordType = 0x01913300, GroupType = 0x01909C38;
    private const int RecordSize = 0xE0, RecordMatrix = 0x40, RecordSphere = 0x80, RecordModel = 0xA0, RecordName = 0xB8;
    private const int GroupName = 0x08, GroupBox = 0x24, GroupRecords = 0xFC, GroupCount = 0x100, GroupSize = 0x104;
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
        var variants = VariantRecords(res);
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
        return placements;
    }

    // Records of the groups that are another state of a group of the same name but a higher number, in the same place
    // (beh_house02x, the boarded-up house, over beh_house01x): the lowest number is the usual state.
    private static HashSet<int> VariantRecords(Resource res)
    {
        var groups = new List<(string Stem, int Number, Vector3 Min, Vector3 Max, int Records, int Count)>();
        for (int at = 0; at + GroupSize <= res.Data.Length; at += 16)
        {
            if (res.UInt(at) != GroupType)
                continue;
            int box = res.Pointer(at + GroupBox), records = res.Pointer(at + GroupRecords);
            var match = res.String(res.Pointer(at + GroupName)) is { } name ? Numbered().Match(name) : Match.Empty;
            if (!match.Success || box < 0 || records < 0)
                continue;
            var (a, b) = (res.Vector(box), res.Vector(box + 16));
            groups.Add((match.Groups[1].Value.ToLowerInvariant() + match.Groups[3].Value.ToLowerInvariant(), int.Parse(match.Groups[2].Value),
                Vector3.Min(a, b), Vector3.Max(a, b), records, res.UShort(at + GroupCount)));
        }
        var variants = new HashSet<int>();
        foreach (var group in groups)
        {
            if (!groups.Any(other => other.Stem == group.Stem && other.Number < group.Number && SameGround(group.Min, group.Max, other.Min, other.Max)))
                continue;
            for (int k = 0; k < group.Count; k++)
                variants.Add(group.Records + k * RecordSize);
        }
        return variants;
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
