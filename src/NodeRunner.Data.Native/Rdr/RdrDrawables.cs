using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Textures;
using Resource = NodeRunner.Data.Native.Gta4.Gta4Drawables.Resource;

namespace NodeRunner.Data.Native.Rdr;

// Reads Red Dead Redemption models. Drawables, models and geometries are laid out as in GTA IV, except that vertex
// buffers keep their data at 0x10 and their declaration at 0x18, and that shaders are compact (see ReadShaders). The
// game's world is Y-up: positions and normals are turned to NodeRunner's Z-up, (x, y, z) -> (x, -z, y).
public static class RdrDrawables
{
    private const int MaxVertices = 0x10000;
    // Visual dictionary (".wvd"): drawable name hashes at 0x18, drawables at 0x20, their texture dictionary at 0x28.
    private const int DictionaryHashes = 0x18, DictionaryItems = 0x20, DictionaryTextures = 0x28;
    // Drawable: shader group at 8, skeleton at 0x0C, model lists of the 4 levels of detail at 0x40. Shader group:
    // textures at 4, shaders at 8. Model: bone it hangs from in byte 0x17.
    private const int DrawableShaderGroup = 0x08, DrawableSkeleton = 0x0C, DrawableModels = 0x40, ShaderGroupTextures = 0x04,
        ShaderGroupShaders = 0x08, ModelBone = 0x17;
    // Skeleton: bones at 0, matrices relative to the parent bone at 0x10, bone count (ushort) at 0x18. Bone (0xE0
    // bytes): parent at 0x10.
    private const int SkeletonBones = 0x00, SkeletonMatrices = 0x10, SkeletonBoneCount = 0x18, BoneSize = 0xE0, BoneParent = 0x10;

    // A shader: its name (from the hash of its file name in shaders.rpf), its colour texture, all its textures and its
    // vector values (by register).
    private sealed record Shader(string? Name, string? Diffuse, IReadOnlyList<string> Textures, IReadOnlyDictionary<int, Vector4> Vectors);

    // Textures of the dictionary itself, without its models (a place's "<place>.wvd" holds only the textures its
    // buildings share).
    public static Dictionary<uint, TextureData> ReadDictionaryTextures(Resource res) =>
        Gta4Textures.ReadDictionary(res, res.Pointer(DictionaryTextures), TextureFields.Rdr);

    // sharedTextures: textures the models may also use, after their own.
    public static Dictionary<uint, ModelData> ReadDictionary(Resource res, IReadOnlyDictionary<uint, string> shaderNames,
        IReadOnlyDictionary<uint, TextureData>? sharedTextures = null)
    {
        var models = new Dictionary<uint, ModelData>();
        var textures = ReadDictionaryTextures(res);
        foreach (var (hash, texture) in sharedTextures ?? new Dictionary<uint, TextureData>())
            textures.TryAdd(hash, texture);
        int hashes = res.Pointer(DictionaryHashes);
        int i = 0;
        foreach (int drawable in res.Pointers(DictionaryItems))
        {
            uint hash = res.UInt(hashes + i++ * 4);
            if (ReadDrawable(res, drawable, hash, shaderNames, textures) is { } model)
                models[hash] = model;
        }
        return models;
    }

    // tinted: the vertex colour tints the textures (the places' models; not the fragments, plants among them, whose
    // vertex colours hold something else).
    public static ModelData? ReadDrawable(Resource res, int drawable, uint nameHash, IReadOnlyDictionary<uint, string> shaderNames,
        IReadOnlyDictionary<uint, TextureData> textures, bool tinted = true)
    {
        if (drawable < 0)
            return null;
        int group = res.Pointer(drawable + DrawableShaderGroup);
        var shaders = ReadShaders(res, group, shaderNames);
        var poses = BonePoses(res, res.Pointer(drawable + DrawableSkeleton));
        var meshes = new List<ModelMesh>();
        // The most detailed level the drawable has ("_med" files start at the second one).
        int lod = -1;
        for (int level = 0; level < 4 && lod < 0; level++)
            lod = res.Pointer(drawable + DrawableModels + level * 4);
        if (lod >= 0)
        {
            foreach (int model in res.Pointers(lod))
            {
                int bone = model >= 0 && model + ModelBone < res.Data.Length ? res.Data[model + ModelBone] : 0;
                ReadModel(res, model, shaders, bone < poses.Length ? poses[bone] : Matrix4x4.Identity, meshes, tinted);
            }
        }
        if (meshes.Count == 0)
            return null;
        if (group >= 0 && res.Pointer(group + ShaderGroupTextures) is var own and >= 0)
        {
            var merged = new Dictionary<uint, TextureData>(textures);
            foreach (var (hash, texture) in Gta4Textures.ReadDictionary(res, own, TextureFields.Rdr))
                merged.TryAdd(hash, texture);
            textures = merged;
        }
        var (min, max) = Bounds(meshes);
        return new ModelData { NameHash = nameHash, BoundsMin = min, BoundsMax = max, Meshes = meshes, EmbeddedTextures = textures };
    }

    internal static (Vector3 Min, Vector3 Max) Bounds(IEnumerable<ModelMesh> meshes)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var mesh in meshes)
        {
            foreach (var p in mesh.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
        return (min, max);
    }

    // Fragment (".wft"): its drawable at 0xB4 holds the whole model (the pieces at 0xD4 have no geometry of their own),
    // its texture dictionary is at 0x1F0.
    private const int FragmentDrawable = 0xB4, FragmentTextures = 0x1F0;

    // sharedTextures: textures the model may also use, after its own.
    public static ModelData? ReadFragment(Resource res, uint nameHash, IReadOnlyDictionary<uint, string> shaderNames,
        IReadOnlyDictionary<uint, TextureData>? sharedTextures = null)
    {
        var textures = Gta4Textures.ReadDictionary(res, res.Pointer(FragmentTextures), TextureFields.Rdr);
        foreach (var (hash, texture) in sharedTextures ?? new Dictionary<uint, TextureData>())
            textures.TryAdd(hash, texture);
        return ReadDrawable(res, res.Pointer(FragmentDrawable), nameHash, shaderNames, textures, tinted: false);
    }

    // Pose of each bone in the model (game axes): its matrix, relative to its parent, times the parent's pose.
    private static Matrix4x4[] BonePoses(Resource res, int skeleton)
    {
        int matrices = skeleton >= 0 ? res.Pointer(skeleton + SkeletonMatrices) : -1;
        int bones = skeleton >= 0 ? res.Pointer(skeleton + SkeletonBones) : -1;
        int count = matrices >= 0 && bones >= 0 ? res.UShort(skeleton + SkeletonBoneCount) : 0;
        if ((long)matrices + count * 64L > res.Data.Length || (long)bones + count * (long)BoneSize > res.Data.Length)
            count = 0;
        var poses = new Matrix4x4[count];
        var done = new bool[count];
        for (int b = 0; b < count; b++)
            Pose(b, 0);
        return poses;

        Matrix4x4 Pose(int b, int depth)
        {
            if (done[b])
                return poses[b];
            int at = matrices + b * 64;
            var local = new Matrix4x4(
                res.Float(at), res.Float(at + 4), res.Float(at + 8), 0f,
                res.Float(at + 16), res.Float(at + 20), res.Float(at + 24), 0f,
                res.Float(at + 32), res.Float(at + 36), res.Float(at + 40), 0f,
                res.Float(at + 48), res.Float(at + 52), res.Float(at + 56), 1f);
            int parentAt = res.Pointer(bones + b * BoneSize + BoneParent);
            int parent = parentAt >= bones && (parentAt - bones) % BoneSize == 0 ? (parentAt - bones) / BoneSize : -1;
            // A broken (looping) chain stops after a few steps.
            poses[b] = parent >= 0 && parent < count && parent != b && depth < 64 ? local * Pose(parent, depth + 1) : local;
            done[b] = true;
            return poses[b];
        }
    }

    // Y-up to Z-up.
    internal static Vector3 ToZUp(Vector3 v) => new(v.X, -v.Z, v.Y);

    private const string FlatGround = "fdtile_";
    private static readonly string[] NotColour = ["fbtile_", "cm1_", "cm2_"];

    // Shader (0x20 bytes): parameters at 0, type hash at 4, parameter count in byte 8. Parameter (8 bytes): kind in its
    // first byte (0 = texture, 1 = one vector), register in the second, then a pointer to the value; the first texture
    // is the colour texture. Texture reference: name at 0x18.
    private static List<Shader> ReadShaders(Resource res, int group, IReadOnlyDictionary<uint, string> names)
    {
        var shaders = new List<Shader>();
        if (group < 0)
            return shaders;
        foreach (int shader in res.Pointers(group + ShaderGroupShaders))
        {
            if (shader < 0)
            {
                shaders.Add(new Shader(null, null, [], new Dictionary<int, Vector4>()));
                continue;
            }
            int parameters = res.Pointer(shader);
            int count = shader + 8 < res.Data.Length ? res.Data[shader + 8] : 0;
            string? diffuse = null;
            var all = new List<string>();
            var vectors = new Dictionary<int, Vector4>();
            for (int i = 0; i < count && parameters >= 0; i++)
            {
                uint head = res.UInt(parameters + i * 8);
                if ((head & 0xFF) == 1)
                {
                    int value = res.Pointer(parameters + i * 8 + 4);
                    if (value >= 0 && value + 16 <= res.Data.Length)
                        vectors[(int)(head >> 8) & 0xFF] = new Vector4(res.Float(value), res.Float(value + 4), res.Float(value + 8), res.Float(value + 12));
                    continue;
                }
                if ((head & 0xFF) != 0)
                    continue;
                int texture = res.Pointer(parameters + i * 8 + 4);
                if (texture < 0 || res.String(res.Pointer(texture + 0x18)) is not { Length: > 0 } text)
                    continue;
                string name = Gta4Textures.BareName(text).ToLowerInvariant();
                all.Add(name);
                // The far ground's colour, flattened by the game ("fdtile_*"), wins; its light and relief ("fbtile_*")
                // and the near ground's blend maps ("cm1_*", "cm2_*") are no colour.
                if (name.StartsWith(FlatGround, StringComparison.Ordinal))
                    diffuse = name;
                else if (!NotColour.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
                    && diffuse?.StartsWith(FlatGround, StringComparison.Ordinal) != true)
                    diffuse ??= name;
            }
            shaders.Add(new Shader(names.GetValueOrDefault(res.UInt(shader + 4)), diffuse, all, vectors));
        }
        return shaders;
    }

    // Model: geometries at 4, shader of each geometry (ushort) at 0x10.
    private static void ReadModel(Resource res, int model, List<Shader> shaders, Matrix4x4 pose, List<ModelMesh> meshes, bool tinted)
    {
        if (model < 0)
            return;
        int shaderMap = res.Pointer(model + 0x10);
        int index = 0;
        foreach (int geometry in res.Pointers(model + 0x04))
        {
            int shaderIndex = shaderMap >= 0 ? res.UShort(shaderMap + index * 2) : 0;
            index++;
            var shader = shaderIndex < shaders.Count ? shaders[shaderIndex] : null;
            if (ReadGeometry(res, geometry, shader, pose, tinted) is { } mesh)
                meshes.Add(mesh);
        }
    }

    // Geometry: vertex buffer at 0x0C, index buffer at 0x1C, kind of primitive (ushort) at 0x36: 3 triangle list, 4
    // triangle strip (the ground's far tiles). Vertex buffer: vertex count at 4, stride at 0x0C, data at 0x10,
    // declaration at 0x18. Index buffer: count at 4, data at 8 (ushort).
    private const int GeometryPrimitive = 0x36, TriangleStrip = 4;
    private static ModelMesh? ReadGeometry(Resource res, int geometry, Shader? shader, Matrix4x4 pose, bool tinted)
    {
        if (geometry < 0 || IsHidden(shader))
            return null;
        int vertexBuffer = res.Pointer(geometry + 0x0C);
        int indexBuffer = res.Pointer(geometry + 0x1C);
        if (vertexBuffer < 0 || indexBuffer < 0)
            return null;
        int vertexCount = (int)res.UInt(vertexBuffer + 4);
        int stride = (int)res.UInt(vertexBuffer + 0x0C);
        int vertices = res.Pointer(vertexBuffer + 0x10);
        int declaration = res.Pointer(vertexBuffer + 0x18);
        int indexCount = (int)res.UInt(indexBuffer + 4);
        int indices = res.Pointer(indexBuffer + 8);
        if (vertexCount <= 0 || vertexCount > MaxVertices || stride <= 0 || declaration < 0 || vertices < 0 || indices < 0
            || indexCount < 3 || (long)vertices + (long)vertexCount * stride > res.Data.Length
            || (long)indices + indexCount * 2L > res.Data.Length)
            return null;
        var layout = Gta4Drawables.VertexLayout.Read(res, declaration, stride);
        if (layout is null)
            return null;

        string? name = shader?.Name;
        var layers = GroundLayers(shader);
        bool laidOnGround = name?.StartsWith("rdr2_cliffwall", StringComparison.Ordinal) == true;
        // Roads, trails and river banks laid on the ground: their texture by the world position (their coordinates
        // follow the game's own road layout).
        bool track = laidOnGround && shader?.Diffuse is { } trackTexture && Tracks.Any(t => trackTexture.StartsWith(t, StringComparison.Ordinal));
        // Cliffs may follow the second set of coordinates (see below).
        var second = (layers is not null || laidOnGround && !track) && layout.HasTexCoord(1)
            && shader?.Diffuse?.StartsWith(FlatGround, StringComparison.Ordinal) != true ? new Vector2[vertexCount] : null;
        var positions = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var texCoords = new Vector2[vertexCount];
        var colors = new Vector4[vertexCount];
        var maskCoords = layers is null ? null : new Vector2[vertexCount];
        var weights = layers is null ? null : new Vector4[vertexCount];
        var span = res.Data.AsSpan(vertices, vertexCount * stride);
        bool posed = !pose.IsIdentity;
        for (int v = 0; v < vertexCount; v++)
        {
            var vertex = span.Slice(v * stride, stride);
            positions[v] = ToZUp(posed ? Vector3.Transform(layout.Position(vertex), pose) : layout.Position(vertex));
            var normal = layout.Normal(vertex);
            normals[v] = ToZUp(posed && Vector3.TransformNormal(normal, pose) is var turned && turned.LengthSquared() > 1e-12f
                ? Vector3.Normalize(turned)
                : normal);
            texCoords[v] = layout.TexCoord(vertex);
            if (second is not null)
                second[v] = layout.TexCoord(vertex, 1);
            colors[v] = layout.Color(vertex);
            if (layers is not null)
            {
                maskCoords![v] = layout.TexCoord(vertex) * layers.MaskScale + layers.MaskOffset;
                // Second colour: 1 on the cliff's side of the band joining the ground to a cliff, 0 elsewhere.
                weights![v] = new Vector4(layers.Cliff is null ? 0f : layout.Color(vertex, second: true).X, 0f, 0f, 0f);
            }
        }

        var list = new ushort[indexCount];
        for (int i = 0; i < indexCount; i++)
        {
            ushort value = res.UShort(indices + i * 2);
            if (value >= vertexCount)
                return null;
            list[i] = value;
        }
        var triangles = res.UShort(geometry + GeometryPrimitive) == TriangleStrip ? StripToList(list) : list[..(indexCount - indexCount % 3)];
        if (triangles.Length == 0)
            return null;
        if (!layout.HasNormal)
            Gta4Drawables.FlatNormals(positions, triangles, normals);
        // When the first set spans the square of ground (the detailed ground's), the texture follows the second one.
        if (second is not null && (layers is not null || MetresPerRepeat(positions, texCoords, triangles) > TileCoordinates))
            texCoords = second;
        if (track)
        {
            for (int v = 0; v < vertexCount; v++)
                texCoords[v] = new Vector2(positions[v].X, positions[v].Y) / TrackRepeat;
        }

        return new ModelMesh
        {
            Positions = positions,
            Normals = normals,
            TexCoords = texCoords,
            Colors = colors,
            Indices = triangles,
            DiffuseTextureName = layers?.Layers[0] ?? shader?.Diffuse,
            Terrain = layers is null ? null : new TerrainBlend
            {
                LayerNames = [.. layers.Layers[1..], layers.Masks[1], layers.Cliff],
                MaskName = layers.Masks[0],
                Mode = TerrainBlendMode.SixLayers,
                Weights = weights!,
                MaskTexCoords = maskCoords!,
                DetailScale = layers.DetailScale,
            },
            ShaderHash = name is null ? 0 : Joaat.Hash(name),
            BlendMode = BlendModeOf(name),
            // The vertex colour tints the texture (white on most meshes: a building's paint, a roof's colour, the
            // shade of a road); not the ground's flattened colours, the lights or the water.
            VertexColored = tinted && layers is null && shader?.Diffuse?.StartsWith(FlatGround, StringComparison.Ordinal) != true
                && name?.Contains("glow", StringComparison.Ordinal) != true && BlendModeOf(name) != MeshBlendMode.Water,
            Emission = name is not null && name.Contains("glow", StringComparison.Ordinal) ? MeshEmission.Night : MeshEmission.None,
        };
    }

    private static readonly string[] Tracks = ["road_", "terraintrails_", "rr_gravel_", "river_"];

    // Size of the ground covered by one repeat of a road's texture (m).
    private const float TrackRepeat = 8f;

    // Coordinates spanning more than this per repeat of the texture are the ground square's, not the texture's own.
    private const float TileCoordinates = 300f;

    // Size of the ground covered by one repeat of the texture (from the areas of the triangles and of their coordinates).
    private static float MetresPerRepeat(Vector3[] positions, Vector2[] coordinates, ushort[] triangles)
    {
        double area = 0, mapped = 0;
        for (int t = 0; t + 2 < triangles.Length; t += 3)
        {
            int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
            area += Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]).Length();
            var e1 = coordinates[b] - coordinates[a];
            var e2 = coordinates[c] - coordinates[a];
            mapped += Math.Abs(e1.X * e2.Y - e1.Y * e2.X);
        }
        return mapped > 0 ? (float)Math.Sqrt(area / mapped) : 0f;
    }

    // The detailed ground (level 0 of terrainlodres.rpf): six layers ("<area>_0N_dst_x", their relief "_dst_nn*" left
    // out) weighed by two masks ("cm1_*": layers 1 to 3 in red, green, blue; "cm2_*": 4 to 6), and, where the ground
    // meets a cliff ("rdr2_terrain_blend"), the cliff's texture ("<area>_cliff_N"). The first texture coordinates span
    // a square of 1 024 m; the masks cover a part of it (shader values: scale (s, s), then the offset in the next
    // register), the layers repeat many times across it (shader value (n, n), about every 5 m).
    private sealed record Ground(string[] Layers, string[] Masks, string? Cliff, float MaskScale, Vector2 MaskOffset, float DetailScale);

    private const float GroundSquare = 1024f, DefaultDetailRepeat = 192f;

    private static Ground? GroundLayers(Shader? shader)
    {
        if (shader?.Name is not ("rdr2_terrain" or "rdr2_terrain_blend"))
            return null;
        var layers = shader.Textures.Where(t => t.EndsWith("_dst_x", StringComparison.Ordinal)).ToArray();
        string? cm1 = shader.Textures.FirstOrDefault(t => t.StartsWith("cm1_", StringComparison.Ordinal));
        string? cm2 = shader.Textures.FirstOrDefault(t => t.StartsWith("cm2_", StringComparison.Ordinal));
        if (layers.Length != 6 || cm1 is null || cm2 is null)
            return null;
        string? cliff = shader.Name == "rdr2_terrain_blend"
            ? shader.Textures.FirstOrDefault(t => t.Contains("_cliff", StringComparison.Ordinal) && !t.EndsWith("_n", StringComparison.Ordinal))
            : null;
        float scale = 1f, repeat = DefaultDetailRepeat;
        var offset = Vector2.Zero;
        foreach (var (register, value) in shader.Vectors.OrderBy(v => v.Key))
        {
            if (value.X != value.Y || value.Z != 0f || value.W != 0f)
                continue;
            if (value.X >= 16f)
                repeat = value.X;
            else if (value.X > 1.5f && shader.Vectors.TryGetValue(register + 1, out var next))
                (scale, offset) = (value.X, new Vector2(next.X, next.Y));
        }
        return new Ground(layers, [cm1, cm2], cliff, scale, offset, repeat / GroundSquare);
    }

    // Each index after the first two makes a triangle with the two before it, turned every other time; triangles with
    // a repeated corner only join the strips.
    private static ushort[] StripToList(ushort[] strip)
    {
        var list = new List<ushort>(Math.Max(0, strip.Length - 2) * 3);
        for (int i = 0; i + 2 < strip.Length; i++)
        {
            ushort a = strip[i], b = strip[i + 1], c = strip[i + 2];
            if (a == b || b == c || a == c)
                continue;
            if ((i & 1) == 0)
                list.AddRange([a, b, c]);
            else
                list.AddRange([b, a, c]);
        }
        return [.. list];
    }

    // Surfaces only for the game's own passes (shadows), and the blurred wheels it swaps in at speed.
    private static bool IsHidden(Shader? shader) =>
        shader?.Name is "rdr2_shadowonly" || shader?.Diffuse?.Contains("blur", StringComparison.Ordinal) == true;

    // Rivers, lakes, ponds and the sea are drawn by NodeRunner's water; the foam laid on them ("waterdecal") is not.
    private static MeshBlendMode BlendModeOf(string? shader) => shader switch
    {
        null => MeshBlendMode.Opaque,
        _ when shader.EndsWith("_water", StringComparison.Ordinal) || shader.EndsWith("_water_joint", StringComparison.Ordinal)
            => MeshBlendMode.Water,
        _ when shader.Contains("glass", StringComparison.Ordinal) || shader.Contains("decal", StringComparison.Ordinal)
            || shader.Contains("water", StringComparison.Ordinal) || shader.Contains("glow", StringComparison.Ordinal)
            || shader is "rdr2_poster" or "rdr2_graffiti" or "rdr2_alpha_blend" => MeshBlendMode.Translucent,
        _ when shader.Contains("alpha", StringComparison.Ordinal) || shader.Contains("foliage", StringComparison.Ordinal)
            || shader.Contains("grass", StringComparison.Ordinal) || shader.Contains("hair", StringComparison.Ordinal)
            || shader.Contains("fur", StringComparison.Ordinal) => MeshBlendMode.Cutout,
        _ => MeshBlendMode.Opaque,
    };
}

// Models of a Red Dead Redemption installation: ".wvd" visual dictionaries give every model they hold, by name hash (a
// place's shared textures, "<place>.wvd", are its texture dictionary: RdrScene); ".wft" fragments one model named after
// the file, with the textures of the dictionary beside it ("name_hilod.wtd").
public sealed class RdrModelReader(RdrFileSystem files) : IModelReader
{
    private IReadOnlyDictionary<uint, string>? _shaderNames;

    // Shader names by hash, from the file names of shaders.rpf.
    public IReadOnlyDictionary<uint, string> ShaderNames => _shaderNames ??= files.AllFiles
        .Where(p => p.Contains(@"shaders.rpf\", StringComparison.OrdinalIgnoreCase))
        .Select(p => Path.GetFileNameWithoutExtension(p).ToLowerInvariant())
        .Distinct()
        .ToDictionary(Joaat.Hash, n => n);

    // Models moved around their middle (RdrScene.Recentered), set once the map is built.
    public IReadOnlyDictionary<string, IReadOnlyDictionary<uint, Vector3>>? Recentered { get; set; }

    public IReadOnlyDictionary<uint, ModelData> ReadModels(string path)
    {
        if (files.ReadResource(path) is not { } resource)
            return new Dictionary<uint, ModelData>();
        var res = new Resource(resource.Data, resource.SystemSize);
        Dictionary<uint, ModelData> models;
        try
        {
            models = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".wvd" => RdrDrawables.ReadDictionary(res, ShaderNames),
                ".wft" => Fragment(res, path),
                _ => new Dictionary<uint, ModelData>(),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException($"{path} : modèle illisible ({ex.Message})", ex);
        }
        if (Recentered?.GetValueOrDefault(path) is { } moved)
        {
            foreach (var (hash, middle) in moved)
                if (models.TryGetValue(hash, out var model))
                    models[hash] = Moved(model, -middle);
        }
        return models;
    }

    private static ModelData Moved(ModelData model, Vector3 by)
    {
        foreach (var mesh in model.Meshes)
            for (int i = 0; i < mesh.Positions.Length; i++)
                mesh.Positions[i] += by;
        return new ModelData
        {
            NameHash = model.NameHash,
            BoundsMin = model.BoundsMin + by,
            BoundsMax = model.BoundsMax + by,
            Meshes = model.Meshes,
            EmbeddedTextures = model.EmbeddedTextures,
            Skeleton = model.Skeleton,
        };
    }

    private Dictionary<uint, ModelData> Fragment(Resource res, string path)
    {
        uint hash = Joaat.Hash(Path.GetFileNameWithoutExtension(path));
        string textures = Path.ChangeExtension(path, null) + "_hilod.wtd";
        var shared = files.FileExists(textures) ? new RdrTextureReader(files).ReadTextures(textures) : null;
        return RdrDrawables.ReadFragment(res, hash, ShaderNames, shared) is { } model
            ? new Dictionary<uint, ModelData> { [hash] = model }
            : new Dictionary<uint, ModelData>();
    }
}
