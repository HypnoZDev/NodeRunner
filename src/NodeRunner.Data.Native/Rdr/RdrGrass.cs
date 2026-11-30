using System.Globalization;
using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// A square of grass (about 32 m) of a grass file: its kind ("hen_grass03"), its box (Z-up) and its tufts.
public sealed record RdrGrassPatch(string Kind, Vector3 Min, Vector3 Max, int Tufts, int TuftData);

// The look of a kind of grass (patches.txt): its texture (in grassres.rpf, "<texture>_out") and the part of it holding
// the blades (u0, u1, v0, v1).
public readonly record struct RdrGrassLook(string Texture, Vector4 Clip);

// Grass files (grassres.rpf, "grass_instancefile_<square>.wsg"): at 0x08 the list of the patches (pointers, count at
// 0x0C). Patch (0x70 bytes, game axes): maximum at 0x10, minimum at 0x20, size at 0x30, tufts at 0x58 (count at 0x04,
// data at 0x10), kind at 0x60. Tuft: 4 bytes, the fractions of the box along z, up and x, then its size. The game draws
// every tuft as a card of blades built in its shader; NodeRunner builds one model per patch with a card of its own.
public static class RdrGrass
{
    private const int Patches = 0x08, PatchCount = 0x0C, PatchMax = 0x10, PatchMin = 0x20, PatchTufts = 0x58, PatchKind = 0x60;
    private const int TuftCount = 0x04, TuftData = 0x10;

    // Card of a tuft at full size (the fourth byte at 255), in metres before the part of the texture is applied.
    private const float CardWidth = 3.8f, CardHeight = 2f, CardLean = 0.1f;
    private const int Turns = 16;

    // Shade of the blades, as the ground's vertex colours around them (the game tints its grass by a map of its own).
    private const float Shade = 0.45f;

    // Room around the tufts' positions for the cards themselves.
    private static readonly Vector3 Margin = new(2f, 2f, 2f);

    public static bool IsGrassFile(string path) =>
        path.EndsWith(".wsg", StringComparison.OrdinalIgnoreCase)
        && path.Contains(@"\grassres.rpf\", StringComparison.OrdinalIgnoreCase);

    public static bool IsLookFile(string path) =>
        path.EndsWith(@"\grassres\patches.txt", StringComparison.OrdinalIgnoreCase);

    // Name of the model of a patch: the file's name and the patch's number.
    public static string ModelName(string path, int patch) => $"{Path.GetFileNameWithoutExtension(path).ToLowerInvariant()}_{patch}";

    public static uint ModelHash(string path, int patch) => Joaat.Hash(ModelName(path, patch));

    public static List<RdrGrassPatch> Read(Resource res)
    {
        var patches = new List<RdrGrassPatch>();
        int list = res.Pointer(Patches);
        int count = list < 0 ? 0 : res.UShort(PatchCount);
        for (int i = 0; i < count; i++)
        {
            int patch = res.Pointer(list + i * 4);
            int tufts = patch < 0 ? -1 : res.Pointer(patch + PatchTufts);
            if (tufts < 0)
            {
                patches.Add(new RdrGrassPatch("", Vector3.Zero, Vector3.Zero, 0, -1));
                continue;
            }
            var a = RdrDrawables.ToZUp(res.Vector(patch + PatchMin));
            var b = RdrDrawables.ToZUp(res.Vector(patch + PatchMax));
            int data = res.Pointer(tufts + TuftData);
            int number = data < 0 ? 0 : (int)Math.Min(res.UInt(tufts + TuftCount), (uint)((res.Data.Length - data) / 4));
            string kind = res.String(res.Pointer(patch + PatchKind)) ?? "";
            patches.Add(new RdrGrassPatch(kind.ToLowerInvariant(), Vector3.Min(a, b), Vector3.Max(a, b), number, data));
        }
        return patches;
    }

    // The box of a patch's model, around its middle (where its object stands).
    public static (Vector3 Middle, Vector3 Min, Vector3 Max) Bounds(RdrGrassPatch patch)
    {
        var middle = (patch.Min + patch.Max) * 0.5f;
        return (middle, patch.Min - middle - Margin, patch.Max - middle + Margin);
    }

    // Kinds of grass by name: "kind" "texture" 1 cliparea u0 u1 v0 v1.
    public static Dictionary<string, RdrGrassLook> ReadLooks(string text)
    {
        var looks = new Dictionary<string, RdrGrassLook>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int clip = Array.FindIndex(parts, p => p.Equals("cliparea", StringComparison.OrdinalIgnoreCase));
            if (parts.Length < 2 || clip < 0 || clip + 4 >= parts.Length)
                continue;
            float Value(int i) => float.TryParse(parts[clip + i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
            looks[parts[0].Trim('"')] = new RdrGrassLook(parts[1].Trim('"').ToLowerInvariant() + "_out", new Vector4(Value(1), Value(2), Value(3), Value(4)));
        }
        return looks;
    }

    // The models of a grass file, one per patch, around their middles.
    public static Dictionary<uint, ModelData> Models(Resource res, string path, IReadOnlyDictionary<string, RdrGrassLook> looks)
    {
        var models = new Dictionary<uint, ModelData>();
        var patches = Read(res);
        for (int i = 0; i < patches.Count; i++)
        {
            var patch = patches[i];
            if (patch.Tufts == 0)
                continue;
            var look = looks.GetValueOrDefault(patch.Kind, new RdrGrassLook(patch.Kind + "_out", new Vector4(0f, 1f, 0f, 1f)));
            var (middle, min, max) = Bounds(patch);
            uint hash = ModelHash(path, i);
            models[hash] = new ModelData
            {
                NameHash = hash,
                BoundsMin = min,
                BoundsMax = max,
                Meshes = Cards(res, patch, middle, look),
            };
        }
        return models;
    }

    // One mesh per 10 000 tufts (16-bit indices).
    private static List<ModelMesh> Cards(Resource res, RdrGrassPatch patch, Vector3 middle, RdrGrassLook look)
    {
        const int PerMesh = 10_000, Corners = 6;
        var meshes = new List<ModelMesh>();
        var size = patch.Max - patch.Min;
        float clipWidth = look.Clip.Y - look.Clip.X, clipHeight = look.Clip.W - look.Clip.Z;
        for (int first = 0; first < patch.Tufts; first += PerMesh)
        {
            int count = Math.Min(PerMesh, patch.Tufts - first);
            var positions = new Vector3[count * Corners];
            var texCoords = new Vector2[count * Corners];
            var indices = new ushort[count * 12];
            for (int t = 0; t < count; t++)
            {
                int at = patch.TuftData + (first + t) * 4;
                // Fractions along z, up and x (game axes): along -y, up and x once turned Z-up.
                float fz = res.Data[at] / 255f, fUp = res.Data[at + 1] / 255f, fx = res.Data[at + 2] / 255f;
                float scale = res.Data[at + 3] / 255f;
                var foot = new Vector3(patch.Min.X + fx * size.X, patch.Max.Y - fz * size.Y, patch.Min.Z + fUp * size.Z) - middle;
                float angle = (first + t) % Turns * (MathF.PI / Turns);
                var across = new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0f) * (CardWidth * 0.5f * scale * clipWidth);
                var lean = new Vector3(-across.Y, across.X, 0f) * CardLean;
                var up = new Vector3(0f, 0f, CardHeight * scale * clipHeight);
                int v = t * Corners;
                // Bottom row then top row, left to right; v of the texture runs from the top (0) down.
                for (int column = 0; column < 3; column++)
                {
                    float side = column - 1f;
                    float u = look.Clip.X + clipWidth * column * 0.5f;
                    positions[v + column] = foot + across * side;
                    texCoords[v + column] = new Vector2(u, look.Clip.W);
                    positions[v + 3 + column] = foot + across * side + up + lean;
                    texCoords[v + 3 + column] = new Vector2(u, look.Clip.Z);
                }
                int i = t * 12;
                for (int half = 0; half < 2; half++)
                {
                    ushort b = (ushort)(v + half), top = (ushort)(v + 3 + half);
                    indices[i++] = b; indices[i++] = (ushort)(b + 1); indices[i++] = (ushort)(top + 1);
                    indices[i++] = b; indices[i++] = (ushort)(top + 1); indices[i++] = top;
                }
            }
            var normals = new Vector3[positions.Length];
            Array.Fill(normals, Vector3.UnitZ);
            var colors = new Vector4[positions.Length];
            Array.Fill(colors, new Vector4(Shade, Shade, Shade, 1f));
            meshes.Add(new ModelMesh
            {
                Positions = positions,
                Normals = normals,
                TexCoords = texCoords,
                Colors = colors,
                Indices = indices,
                DiffuseTextureName = look.Texture,
                BlendMode = MeshBlendMode.Cutout,
                VertexColored = true,
            });
        }
        return meshes;
    }
}
