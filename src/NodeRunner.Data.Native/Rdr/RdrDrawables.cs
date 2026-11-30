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
public static partial class RdrDrawables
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
        IReadOnlyDictionary<uint, TextureData> textures, bool tinted = true, bool horse = false)
    {
        if (drawable < 0)
            return null;
        int group = res.Pointer(drawable + DrawableShaderGroup);
        var shaders = ReadShaders(res, group, shaderNames);
        var poses = BonePoses(res, res.Pointer(drawable + DrawableSkeleton));
        var meshes = new List<ModelMesh>();
        HashSet<int>? hidden = horse ? [] : null;
        var firstGeometries = new HashSet<(uint Vertices, uint Stride)>();
        // The most detailed level the drawable has ("_med" files start at the second one).
        int lod = -1;
        for (int level = 0; level < 4 && lod < 0; level++)
            lod = res.Pointer(drawable + DrawableModels + level * 4);
        if (lod >= 0)
        {
            foreach (int model in res.Pointers(lod))
            {
                int bone = model >= 0 && model + ModelBone < res.Data.Length ? res.Data[model + ModelBone] : 0;
                int before = meshes.Count;
                ReadModel(res, model, shaders, bone < poses.Length ? poses[bone] : Matrix4x4.Identity, meshes, tinted);
                if (hidden is not null && IsHorseAlternative(res, model, firstGeometries, meshes, before))
                    for (int i = before; i < meshes.Count; i++)
                        hidden.Add(i);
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
        return new ModelData
        {
            NameHash = nameHash, BoundsMin = min, BoundsMax = max, Meshes = meshes, EmbeddedTextures = textures,
            HiddenAtFirst = hidden is { Count: > 0 } ? hidden : null,
        };
    }

    // A horse's file holds every piece the game may put on it, one model each: a second piece the same size as an
    // earlier one is its other version (the western saddle beside the plain one, the hooves with the unicorn's horn
    // beside those without), and the harness is for a wagon's horses only. A ridden horse shows neither.
    private static bool IsHorseAlternative(Resource res, int model, HashSet<(uint, uint)> firstGeometries, List<ModelMesh> meshes, int from)
    {
        bool harness = false;
        for (int i = from; i < meshes.Count; i++)
            harness |= meshes[i].DiffuseTextureName?.StartsWith("p_hor_wagonharness", StringComparison.Ordinal) == true;
        int geometry = model >= 0 ? res.Pointers(model + 0x04).FirstOrDefault(-1) : -1;
        int vertexBuffer = geometry >= 0 ? res.Pointer(geometry + 0x0C) : -1;
        bool repeated = vertexBuffer >= 0 && !firstGeometries.Add((res.UInt(vertexBuffer + 4), res.UInt(vertexBuffer + 0x0C)));
        return harness || repeated;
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

    // detailedTextures: the dictionary beside the fragment ("name_hilod.wtd"), whose textures win over the fragment's
    // own: those are far versions (64 x 64, a horse's coat 8 x 8, against 512 x 512 and 1024 x 1024).
    public static ModelData? ReadFragment(Resource res, uint nameHash, IReadOnlyDictionary<uint, string> shaderNames,
        IReadOnlyDictionary<uint, TextureData>? detailedTextures = null, bool horse = false)
    {
        var textures = new Dictionary<uint, TextureData>(detailedTextures ?? new Dictionary<uint, TextureData>());
        foreach (var (hash, texture) in Gta4Textures.ReadDictionary(res, res.Pointer(FragmentTextures), TextureFields.Rdr))
            textures.TryAdd(hash, texture);
        return ReadDrawable(res, res.Pointer(FragmentDrawable), nameHash, shaderNames, textures, tinted: false, horse);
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

    // Some character shaders list a relief or mask map before the colour: the horses' hair ("horsestandard01_n3",
    // colour in the 6th slot) and the cutscene faces ("wrinklemap1_n1").
    private static bool IsReliefOrMask(string name) =>
        name.StartsWith("wrinklemap", StringComparison.Ordinal) || name.StartsWith("maskmap", StringComparison.Ordinal)
        || ReliefSuffix().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(@"_n\d+$")]
    private static partial System.Text.RegularExpressions.Regex ReliefSuffix();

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
                else if (!NotColour.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) && !IsReliefOrMask(name)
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
            if (ReadGeometry(res, geometry, shader, pose, tinted, out var stains) is { } mesh)
            {
                meshes.Add(mesh);
                if (stains is not null)
                    meshes.Add(stains);
            }
        }
    }

    // Geometry: vertex buffer at 0x0C, index buffer at 0x1C, kind of primitive (ushort) at 0x36: 3 triangle list, 4
    // triangle strip (the ground's far tiles). Vertex buffer: vertex count at 4, stride at 0x0C, data at 0x10,
    // declaration at 0x18. Index buffer: count at 4, data at 8 (ushort).
    private const int GeometryPrimitive = 0x36, TriangleStrip = 4;
    // stains: the third layer of the three-layer shaders, a copy of the mesh drawn over it (see ThirdLayer).
    private static ModelMesh? ReadGeometry(Resource res, int geometry, Shader? shader, Matrix4x4 pose, bool tinted, out ModelMesh? stains)
    {
        stains = null;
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
        // Cliffs, rocks, roads and trails ("rdr2_cliffwall*", and the texture blended into the ground along them) follow
        // the second set of coordinates, times 32 (as the game's vertex shaders do); the first set places the ground's
        // masks and flattened colours.
        bool second = (layers?.Cliff is not null || name?.StartsWith("rdr2_cliffwall", StringComparison.Ordinal) == true)
            && layout.HasTexCoord(1);
        var positions = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var texCoords = new Vector2[vertexCount];
        var colors = new Vector4[vertexCount];
        // Buildings: the dirt laid over the colour ("<place>_dr_*", the second texture, with the second coordinates), the
        // stains, signs and drips of the three-layer shaders (third texture, third coordinates) and the shade of the
        // whole building ("<place>_ao_*", with the next coordinates).
        string? dirt = layers is null && layout.HasTexCoord(1) ? Dirt(shader) : null;
        string? third = dirt is not null && layout.HasTexCoord(3) ? ThirdLayer(shader) : null;
        int occlusionSet = dirt is null ? 1 : third is null && !IsThreeLayers(shader) ? 2 : 3;
        string? occlusion = layers is null && layout.HasTexCoord(occlusionSet) ? Occlusion(shader) : null;
        var dirtCoords = dirt is null ? null : new Vector2[vertexCount];
        var thirdCoords = third is null ? null : new Vector2[vertexCount];
        var occlusionCoords = occlusion is null ? null : new Vector2[vertexCount];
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
            texCoords[v] = second ? layout.TexCoord(vertex, 1) * SecondSetScale : layout.TexCoord(vertex);
            colors[v] = layout.Color(vertex);
            if (dirtCoords is not null)
                dirtCoords[v] = layout.TexCoord(vertex, 1);
            if (thirdCoords is not null)
                thirdCoords[v] = layout.TexCoord(vertex, 2);
            if (occlusionCoords is not null)
                occlusionCoords[v] = layout.TexCoord(vertex, occlusionSet);
            if (layers is not null)
            {
                maskCoords![v] = layout.TexCoord(vertex) * layers.MaskScale + layers.MaskOffset;
                // Second colour: 1 on the cliff's (or road's) side of the band joining the ground to it, 0 elsewhere.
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

        var mesh = new ModelMesh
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
            TintTextureName = dirt,
            TintTexCoords = dirtCoords,
            TintOverlay = dirt is not null,
            OcclusionTextureName = occlusion,
            OcclusionTexCoords = occlusionCoords,
            ShaderHash = name is null ? 0 : Joaat.Hash(name),
            BlendMode = BlendModeOf(name),
            // The vertex colour tints the texture (white on most meshes: a building's paint, a roof's colour, the
            // shade of a road); not the ground's flattened colours, the lights or the water.
            VertexColored = tinted && layers is null && shader?.Diffuse?.StartsWith(FlatGround, StringComparison.Ordinal) != true
                && name?.Contains("glow", StringComparison.Ordinal) != true && BlendModeOf(name) != MeshBlendMode.Water,
            Emission = name is not null && name.Contains("glow", StringComparison.Ordinal) ? MeshEmission.Night : MeshEmission.None,
        };
        // The game blends the third layer by its alpha over the colour and the dirt, before the shade and the vertex
        // colour: the same as the mesh again with that texture, blended over it (same vertices, same depth).
        if (third is not null)
        {
            // Its own positions: recentred models move each mesh's positions in place (RdrModelReader.Moved).
            stains = new ModelMesh
            {
                Positions = (Vector3[])positions.Clone(),
                Normals = normals,
                TexCoords = thirdCoords!,
                Colors = colors,
                Indices = triangles,
                DiffuseTextureName = third,
                OcclusionTextureName = occlusion,
                OcclusionTexCoords = occlusionCoords,
                ShaderHash = mesh.ShaderHash,
                BlendMode = MeshBlendMode.Translucent,
                VertexColored = mesh.VertexColored,
            };
        }
        return mesh;
    }

    private const float SecondSetScale = 32f;

    private static bool IsThreeLayers(Shader? shader) => shader?.Name?.StartsWith("rdr2_layer_3", StringComparison.Ordinal) == true;

    // The third layer of the three-layer shaders ("rdr2_layer_3_*": colour, dirt, this layer, relief, shade): drips,
    // water stains, painted signs, graffiti.
    private static string? ThirdLayer(Shader? shader) =>
        IsThreeLayers(shader) && shader!.Textures.Count > 2 && !shader.Textures[2].EndsWith("_n", StringComparison.Ordinal)
        && !shader.Textures[2].Contains("_ao_", StringComparison.Ordinal) ? shader.Textures[2] : null;

    // The dirt layer of the layered shaders ("rdr2_layer_2/3_*"): their second texture, named "<place>_dr_*".
    private static string? Dirt(Shader? shader) =>
        shader?.Name?.StartsWith("rdr2_layer_", StringComparison.Ordinal) == true && shader.Textures.Count > 1
        && shader.Textures[1].Contains("_dr_", StringComparison.Ordinal) ? shader.Textures[1] : null;

    // The shade of a whole building of the "*_ambocc" shaders: their last texture, named "<place>_ao_*".
    private static string? Occlusion(Shader? shader) =>
        shader?.Name?.Contains("ambocc", StringComparison.Ordinal) == true && shader.Textures.Count > 1
        && shader.Textures[^1].Contains("_ao_", StringComparison.Ordinal) ? shader.Textures[^1] : null;

    // The detailed ground (level 0 of terrainlodres.rpf): six layers ("<area>_0N_dst_x", their relief "_dst_nn*" left
    // out) weighed by two masks ("cm1_*": layers 1 to 3 in red, green, blue; "cm2_*": 4 to 6), and, where the ground
    // meets a cliff or a road ("rdr2_terrain_blend"), the cliff's or road's texture (its first texture). The first texture coordinates span
    // a square of 512 m; the masks cover a part of it (shader values: scale (s, s), then the offset in the next
    // register), the layers repeat many times across it (shader value (n, n), about every 2.7 m).
    private sealed record Ground(string[] Layers, string[] Masks, string? Cliff, float MaskScale, Vector2 MaskOffset, float DetailScale);

    private const float GroundSquare = 512f, DefaultDetailRepeat = 192f;

    private static Ground? GroundLayers(Shader? shader)
    {
        if (shader?.Name is not ("rdr2_terrain" or "rdr2_terrain_blend"))
            return null;
        var layers = shader.Textures.Where(t => t.EndsWith("_dst_x", StringComparison.Ordinal)).ToArray();
        string? cm1 = shader.Textures.FirstOrDefault(t => t.StartsWith("cm1_", StringComparison.Ordinal));
        string? cm2 = shader.Textures.FirstOrDefault(t => t.StartsWith("cm2_", StringComparison.Ordinal));
        if (layers.Length != 6 || cm1 is null || cm2 is null)
            return null;
        string? cliff = shader.Name == "rdr2_terrain_blend" && !shader.Textures[0].EndsWith("_dst_x", StringComparison.Ordinal)
            ? shader.Textures[0]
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

    // Surfaces only for the game's own passes (shadows), the blurred wheels it swaps in at speed, and the untextured
    // cards filling doorways and windows (the game's glow of a lit room, drawn white over every opening otherwise).
    private static bool IsHidden(Shader? shader) =>
        shader?.Name is "rdr2_shadowonly" or "rdr2_door_glow" or "rdr2_window_glow"
        || shader?.Diffuse?.Contains("blur", StringComparison.Ordinal) == true;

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
public sealed partial class RdrModelReader(RdrFileSystem files) : IModelReader
{
    private IReadOnlyDictionary<uint, string>? _shaderNames;

    // Shader names by hash, from the file names of shaders.rpf.
    public IReadOnlyDictionary<uint, string> ShaderNames => _shaderNames ??= files.AllFiles
        .Where(p => p.Contains(@"shaders.rpf\", StringComparison.OrdinalIgnoreCase))
        .Select(p => Path.GetFileNameWithoutExtension(p).ToLowerInvariant())
        .Distinct()
        .ToDictionary(Joaat.Hash, n => n);

    private IReadOnlyDictionary<string, RdrGrassLook>? _grassLooks;

    // The kinds of grass (patches.txt), read once.
    public IReadOnlyDictionary<string, RdrGrassLook> GrassLooks => _grassLooks ??=
        files.AllFiles.FirstOrDefault(RdrGrass.IsLookFile) is { } path && files.ReadFile(path) is { } bytes
            ? RdrGrass.ReadLooks(System.Text.Encoding.ASCII.GetString(bytes))
            : new Dictionary<string, RdrGrassLook>();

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
                ".wfd" => DetailedFragment(res, path),
                ".wsg" => RdrGrass.Models(res, path, GrassLooks),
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
            HiddenAtFirst = model.HiddenAtFirst,
        };
    }

    // The horses (and the unicorn of Undead Nightmare), not the props named after them (p_gen_horseshoe01x...).
    public static bool IsHorse(string name) => HorseName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(@"^(horse|saddlehorse|unicorn)[a-z]*\d+[a-z]?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex HorseName();

    // The detailed version of a fragment whose ".wft" holds only a far one (trains, characters): "<name>_hilod.wfd",
    // its drawable at 8 and its textures at 0xC. The model is named after the fragment.
    public static string? DetailedFragmentPath(RdrFileSystem files, string fragmentPath)
    {
        string path = Path.ChangeExtension(fragmentPath, null) + "_hilod.wfd";
        return files.FileExists(path) ? path : null;
    }

    private Dictionary<uint, ModelData> DetailedFragment(Resource res, string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith("_hilod", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_medlod", StringComparison.OrdinalIgnoreCase))
            name = name[..name.LastIndexOf('_')];
        uint hash = Joaat.Hash(name);
        var textures = Gta4Textures.ReadDictionary(res, res.Pointer(0x0C), TextureFields.Rdr);
        string beside = Path.Combine(Path.GetDirectoryName(path) ?? "", name + "_hilod.wtd");
        if (files.FileExists(beside))
            foreach (var (textureHash, texture) in new RdrTextureReader(files).ReadTextures(beside))
                textures.TryAdd(textureHash, texture);
        return RdrDrawables.ReadDrawable(res, res.Pointer(0x08), hash, ShaderNames, textures, tinted: false, IsHorse(name)) is { } model
            ? new Dictionary<uint, ModelData> { [hash] = model }
            : new Dictionary<uint, ModelData>();
    }

    private Dictionary<uint, ModelData> Fragment(Resource res, string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        uint hash = Joaat.Hash(name);
        string textures = Path.ChangeExtension(path, null) + "_hilod.wtd";
        var shared = files.FileExists(textures) ? new RdrTextureReader(files).ReadTextures(textures) : null;
        return RdrDrawables.ReadFragment(res, hash, ShaderNames, shared, IsHorse(name)) is { } model
            ? new Dictionary<uint, ModelData> { [hash] = model }
            : new Dictionary<uint, ModelData>();
    }
}
