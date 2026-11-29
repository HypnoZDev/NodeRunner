using System.Numerics;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// An object placed by a place's sector file: its model (by name hash, found in the place's ".wvd" files), its name and
// its placement, turned Z-up like the models. A building already modelled where it stands has no move.
public readonly record struct RdrPlacement(uint ModelHash, string Name, Matrix4x4 Transform, Vector3 SphereCenter, float SphereRadius);

// Sector file of a place (".wsi"): among much else, one record of 0xE0 bytes per placed object, starting with the same
// type identifier: matrix at 0x40 (three axes then the position, each row ending with the 0x7F800001 marker), bounding
// sphere at 0x80, model name hash at 0xA0, name at 0xB8.
public static class RdrSector
{
    private const uint RecordType = 0x01913300;
    private const int RecordSize = 0xE0, RecordMatrix = 0x40, RecordSphere = 0x80, RecordModel = 0xA0, RecordName = 0xB8;
    private const uint RowMarker = 0x7F800001;

    // Game axes (Y-up, row vectors) to NodeRunner's (Z-up), and back.
    private static readonly Matrix4x4 ToZUp = new(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1);
    private static readonly Matrix4x4 FromZUp = Matrix4x4.Transpose(ToZUp);

    public static List<RdrPlacement> Read(Resource res)
    {
        var placements = new List<RdrPlacement>();
        var data = res.Data;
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
                FromZUp * game * ToZUp, RdrDrawables.ToZUp(center), res.Float(at + RecordSphere + 12)));
            at += RecordSize - 16;
        }
        return placements;
    }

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
