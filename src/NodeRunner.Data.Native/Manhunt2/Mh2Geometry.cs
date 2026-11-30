using System.Numerics;
using NodeRunner.Data.Models;

namespace NodeRunner.Data.Native.Manhunt2;

// A block of triangles, the same in models (.mdl) and level scenery (.bsp). Offsets from its start: size +4, number of
// materials +12, number of indices +16, number of vertices +48, vertex size +64, vertex layout +112; then 44 bytes per
// material (index count +24, material number +26, first index +28), the 16-bit indices (a triangle list) and the
// vertices. The game has Y up; NodeRunner has Z up.
internal static class Mh2Geometry
{
    private const int HeaderSize = 148, MaterialSize = 44;

    // Vertex layouts: position, normal (3 shorts and padding), colour (BGRA), then texture coordinates. The skinned
    // ones put 4 bone weights and 4 bone numbers between the position and the normal.
    private const int Plain = 0x52, Textured = 0x152, TwoTextures = 0x252, Skinned = 0x115E, SkinnedTwoTextures = 0x125E;

    public static bool IsAt(Mh2Resource file, int start)
    {
        if (!file.Holds(start, HeaderSize) || file.U32(start + 8) != 0)
            return false;
        int layout = file.U32(start + 112);
        if (NormalOffset(layout) < 0)
            return false;
        long materials = file.U32(start + 12), indices = file.U32(start + 16), vertices = file.U32(start + 48);
        long stride = file.U32(start + 64);
        if (materials is < 0 or > 65535 || indices < 0 || vertices is < 0 or > 65536 || stride < MinimumStride(layout) || stride > 256)
            return false;
        long size = HeaderSize + materials * MaterialSize + indices * 2 + vertices * stride;
        return file.U32(start + 4) == size && file.Holds(start, size);
    }

    // One mesh per material, its vertices those its triangles use; texture(material number) gives its texture. Drawn
    // with holes where the texture is transparent (leaves, fences) unless told otherwise. transform (in the game's
    // space, Y up) is applied before turning to Z up.
    public static List<ModelMesh> Read(Mh2Resource file, int start, Func<int, string?> texture, MeshBlendMode blend = MeshBlendMode.Cutout,
        Matrix4x4? transform = null)
    {
        if (!IsAt(file, start))
            throw new InvalidDataException($"{file.Path} : bloc de géométrie illisible à 0x{start:X}.");
        int materials = file.U32(start + 12), indexCount = file.U32(start + 16), vertexCount = file.U32(start + 48);
        int stride = file.U32(start + 64), layout = file.U32(start + 112);
        int indexStart = start + HeaderSize + materials * MaterialSize;
        int vertexStart = indexStart + indexCount * 2;
        int normal = NormalOffset(layout);
        int uv = normal + 12;
        bool textured = layout != Plain;

        var meshes = new List<ModelMesh>(materials);
        var remap = new int[vertexCount];
        for (int m = 0; m < materials; m++)
        {
            int entry = start + HeaderSize + m * MaterialSize;
            int count = file.U16(entry + 24), material = file.U16(entry + 26), first = file.U16(entry + 28);
            count -= count % 3;
            if (count == 0)
                continue;
            if (first + count > indexCount)
                throw new InvalidDataException($"{file.Path} : triangles hors du bloc à 0x{start:X}.");

            Array.Fill(remap, -1);
            var kept = new List<int>();
            var indices = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                int vertex = file.U16(indexStart + (first + i) * 2);
                if (vertex >= vertexCount)
                    throw new InvalidDataException($"{file.Path} : sommet hors du bloc à 0x{start:X}.");
                if (remap[vertex] < 0)
                {
                    remap[vertex] = kept.Count;
                    kept.Add(vertex);
                }
                indices[i] = (ushort)remap[vertex];
            }

            var positions = new Vector3[kept.Count];
            var normals = new Vector3[kept.Count];
            var texCoords = new Vector2[kept.Count];
            var colors = new Vector4[kept.Count];
            for (int i = 0; i < kept.Count; i++)
            {
                int v = vertexStart + kept[i] * stride;
                var position = new Vector3(file.F32(v), file.F32(v + 4), file.F32(v + 8));
                positions[i] = ZUp(transform is { } move ? Vector3.Transform(position, move) : position);
                var n = new Vector3((short)file.U16(v + normal), (short)file.U16(v + normal + 2), (short)file.U16(v + normal + 4));
                if (transform is { } turn && n != Vector3.Zero)
                    n = Vector3.TransformNormal(n, turn);
                normals[i] = n == Vector3.Zero ? Vector3.UnitZ : ZUp(Vector3.Normalize(n));
                int bgra = file.U32(v + normal + 8);
                colors[i] = new Vector4((bgra >> 16) & 0xFF, (bgra >> 8) & 0xFF, bgra & 0xFF, (bgra >>> 24) & 0xFF) / 255f;
                if (textured)
                    texCoords[i] = new Vector2(file.F32(v + uv), file.F32(v + uv + 4));
            }
            meshes.Add(new ModelMesh
            {
                Positions = positions,
                Normals = normals,
                TexCoords = texCoords,
                Colors = colors,
                Indices = indices,
                DiffuseTextureName = textured ? texture(material) : null,
                BlendMode = blend,
            });
        }
        return meshes;
    }

    // The same mesh drawn another way (models the .glg files call TRANSPARENT).
    public static ModelMesh WithBlend(ModelMesh mesh, MeshBlendMode blend) => new()
    {
        Positions = mesh.Positions,
        Normals = mesh.Normals,
        TexCoords = mesh.TexCoords,
        Colors = mesh.Colors,
        Indices = mesh.Indices,
        DiffuseTextureName = mesh.DiffuseTextureName,
        BlendMode = blend,
    };

    public static Vector3 ZUp(Vector3 yUp) => new(yUp.X, -yUp.Z, yUp.Y);

    private static int NormalOffset(int layout) => layout switch
    {
        Plain or Textured or TwoTextures => 12,
        Skinned or SkinnedTwoTextures => 32,
        _ => -1,
    };

    private static int MinimumStride(int layout) => layout switch
    {
        Plain => 24,
        Textured => 32,
        TwoTextures => 40,
        Skinned => 52,
        _ => 60,
    };
}
