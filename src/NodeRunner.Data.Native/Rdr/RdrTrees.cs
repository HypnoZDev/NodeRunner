using System.Numerics;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// A tree or bush of the vegetation files: its model (the fragment "<species>x.wft") and where it stands, Z-up.
public readonly record struct RdrTree(string Model, Vector3 Position);

// Vegetation file (treeres.rpf, "<square>_spd.wsp"): the species at 0x18 (names of 0x20 bytes, count at 0x1C), the box
// of the square at 0x60 (corner, then size), its cells at 0x90 (0x30 bytes each, count at 0x94). Cell: its plants at
// 0x10 (8 bytes each: position as three 16-bit fractions of the box), then at 0x20 a list of ushorts: 0, then pairs
// (species, end of its plants). The game turns each plant itself: no rotation is stored.
public static class RdrTrees
{
    private const int Species = 0x18, SpeciesCount = 0x1C, SpeciesSize = 0x20, BoxCorner = 0x60, BoxSize = 0x70;
    private const int Cells = 0x90, CellCount = 0x94, CellSize = 0x30, CellPlants = 0x10, CellRuns = 0x20, PlantSize = 8;

    public static List<RdrTree> Read(Resource res)
    {
        var trees = new List<RdrTree>();
        int names = res.Pointer(Species);
        var species = new string?[res.UShort(SpeciesCount)];
        for (int i = 0; i < species.Length && names >= 0; i++)
            species[i] = ModelOf(res.String(names + i * SpeciesSize));
        var corner = res.Vector(BoxCorner);
        var size = res.Vector(BoxSize);
        int cells = res.Pointer(Cells);
        int cellCount = cells < 0 ? 0 : res.UShort(Cells + 4);
        for (int c = 0; c < cellCount; c++)
        {
            int cell = cells + c * CellSize;
            int plants = res.Pointer(cell + CellPlants);
            int plantCount = res.UShort(cell + CellPlants + 4);
            int runs = res.Pointer(cell + CellRuns);
            int runCount = res.UShort(cell + CellRuns + 4);
            if (plants < 0 || runs < 0 || runCount == 0)
                continue;
            int start = res.UShort(runs);
            for (int r = 1; r + 1 < runCount; r += 2)
            {
                int kind = res.UShort(runs + r * 2);
                int end = Math.Min(res.UShort(runs + (r + 1) * 2), plantCount);
                string? model = kind < species.Length ? species[kind] : null;
                for (int i = start; i < end && model is not null; i++)
                {
                    int at = plants + i * PlantSize;
                    var fraction = new Vector3(res.UShort(at), res.UShort(at + 2), res.UShort(at + 4)) / ushort.MaxValue;
                    trees.Add(new RdrTree(model, RdrDrawables.ToZUp(corner + fraction * size)));
                }
                start = end;
            }
        }
        return trees;
    }

    // "st_joshuaTree01.spt" -> "st_joshuatree01x".
    public static string? ModelOf(string? species) =>
        string.IsNullOrEmpty(species) ? null : Path.GetFileNameWithoutExtension(species).ToLowerInvariant() + "x";

    // The turn the game gives a plant, worked out from where it stands (a third of a turn at a time, as it does).
    public static Quaternion TurnAt(Vector3 position)
    {
        uint h = (uint)(int)MathF.Round(position.X * 4f) * 73856093u ^ (uint)(int)MathF.Round(position.Y * 4f) * 19349663u;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, h % 3 * (MathF.Tau / 3f));
    }
}
