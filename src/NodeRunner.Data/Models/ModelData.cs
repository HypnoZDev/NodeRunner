using System.Numerics;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Models;

// The 3D shape of an object (from a .ydr, a .ydd entry or a .yft), at its highest level of detail.
public sealed class ModelData
{
    public required uint NameHash { get; init; }

    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }

    public required IReadOnlyList<ModelMesh> Meshes { get; init; }

    public IReadOnlyDictionary<uint, TextureData> EmbeddedTextures { get; init; } = new Dictionary<uint, TextureData>();

    // The bones the meshes with BoneIndices follow (peds: the skeleton of their .yft), null when none do.
    public SkeletonData? Skeleton { get; init; }

    // Meshes the viewer hides until asked (other versions of a piece the game shows only sometimes), null when none.
    public IReadOnlySet<int>? HiddenAtFirst { get; init; }

    public int TriangleCount => Meshes.Sum(m => m.Indices.Length / 3);
}

// A part of a model drawn with one material: triangles with positions, normals and texture coordinates.
public sealed class ModelMesh
{
    public required Vector3[] Positions { get; init; }

    public required Vector3[] Normals { get; init; }

    public required Vector2[] TexCoords { get; init; }

    // First vertex colour (RGBA, 0 to 1), same length as Positions; white if the file has none.
    public required Vector4[] Colors { get; init; }

    public required ushort[] Indices { get; init; }

    // Meshes that bend with a skeleton (ModelData.Skeleton): for each vertex, up to 4 bones (16 bits each, the first
    // in the lowest bits: the story characters have over 300 bones) and how much each one moves it (adding up to 1).
    // Positions are those of the default pose.
    public ulong[]? BoneIndices { get; init; }

    public Vector4[]? BoneWeights { get; init; }

    public string? DiffuseTextureName { get => _diffuseTextureName; init => _diffuseTextureName = value; }
    private string? _diffuseTextureName;

    // A copy drawn with another colour texture (a ped's clothes in another colour).
    public ModelMesh WithDiffuseTexture(string? name)
    {
        var copy = (ModelMesh)MemberwiseClone();
        copy._diffuseTextureName = name;
        return copy;
    }

    // The same mesh made of some of its vertices (vertices[i] = index of the i-th one kept) and new triangles over them;
    // positions (one per vertex of this mesh) when vertices were moved.
    public ModelMesh Subset(int[] vertices, ushort[] indices, Vector3[]? positions = null)
    {
        static T[] Pick<T>(T[] all, int[] kept) => Array.ConvertAll(kept, i => all[i]);
        static T[]? PickOrNull<T>(T[]? all, int[] kept) => all is null ? null : Pick(all, kept);
        return new ModelMesh
        {
            Positions = Pick(positions ?? Positions, vertices),
            Normals = Pick(Normals, vertices),
            TexCoords = Pick(TexCoords, vertices),
            Colors = Pick(Colors, vertices),
            Indices = indices,
            BoneIndices = PickOrNull(BoneIndices, vertices),
            BoneWeights = PickOrNull(BoneWeights, vertices),
            DiffuseTextureName = DiffuseTextureName,
            BlendMode = BlendMode,
            Emission = Emission,
            VertexColored = VertexColored,
            BakedLighting = BakedLighting,
            ClassicPrelit = ClassicPrelit,
            NightColors = PickOrNull(NightColors, vertices),
            GroundTint = PickOrNull(GroundTint, vertices),
            Fur = Fur,
            FurLengths = PickOrNull(FurLengths, vertices),
            DarkeningDecal = DarkeningDecal,
            Terrain = Terrain is { } t ? new TerrainBlend
            {
                LayerNames = t.LayerNames,
                MaskName = t.MaskName,
                Mode = t.Mode,
                Weights = Pick(t.Weights, vertices),
                MaskTexCoords = Pick(t.MaskTexCoords, vertices),
                DetailScale = t.DetailScale,
            } : null,
            ShaderHash = ShaderHash,
            ShaderTextures = ShaderTextures,
            DiffuseColor = DiffuseColor,
            TintTextureName = TintTextureName,
            TintTexCoords = PickOrNull(TintTexCoords, vertices),
            PaletteTextureName = PaletteTextureName,
            SpecularIntensity = SpecularIntensity,
            SpecularFalloff = SpecularFalloff,
        };
    }

    public uint DiffuseTextureHash => DiffuseTextureName is null ? 0 : Joaat.Hash(DiffuseTextureName);

    public MeshBlendMode BlendMode { get; init; }

    public MeshEmission Emission { get; init; }

    // The colour comes from Colors, not from a texture (shaders cpv_only: e.g. the dark heart of bushes).
    public bool VertexColored { get; init; }

    // Colors hold light worked out in advance (GTA IV: grey, about 0.5 in the open, 0 in nooks and under objects).
    public bool BakedLighting { get; init; }

    // GTA III, Vice City, San Andreas: Colors are the whole light of the surface (pre-lit), to which the renderer adds
    // the ambient light of the hour; NightColors (San Andreas) the same light at night, blended in by the hour.
    public bool ClassicPrelit { get; init; }

    public Vector4[]? NightColors { get; init; }

    // Grass drawn in batches (GTA V grass_batch shaders): how much of each vertex takes the colour of the ground under
    // the tuft (red of the second vertex colour, 0 to 1).
    public float[]? GroundTint { get; init; }

    // Fur of animals (GTA V ped_fur): the mesh drawn again as see-through shells pushed out along the normals.
    // FurLengths: how long the fur is at each vertex (0 = no fur there).
    public FurLook? Fur { get; init; }

    public float[]? FurLengths { get; init; }

    // Shadow or grime laid over a surface by the brightness of its texture: white darkens fully, black leaves the
    // surface as it is (GTA IV "gta_decal_dirt", e.g. shadows painted on interior floors). Drawn translucent.
    public bool DarkeningDecal { get; init; }

    public TerrainBlend? Terrain { get; init; }

    // Hash of the shader's name (e.g. "vehicle_paint1").
    public uint ShaderHash { get; init; }

    // Drawn with a ped shader (skin, clothes, hair of a character): lit as the game lights characters.
    public bool IsCharacter => CharacterShaders.Contains(ShaderHash);

    private static readonly HashSet<uint> CharacterShaders = new[]
    {
        "ped", "ped_alpha", "ped_cloth", "ped_cloth_enveff", "ped_decal", "ped_decal_decoration", "ped_decal_expensive",
        "ped_decal_medals", "ped_decal_nodiff", "ped_default", "ped_default_cloth", "ped_default_cutout", "ped_default_enveff",
        "ped_default_mp", "ped_default_palette", "ped_emissive", "ped_enveff", "ped_fur", "ped_hair_cutout_alpha",
        "ped_hair_spiked", "ped_nopeddamagedecals", "ped_palette", "ped_wrinkle", "ped_wrinkle_cloth",
        "ped_wrinkle_cloth_enveff", "ped_wrinkle_cs", "ped_wrinkle_enveff",
    }.Select(Joaat.Hash).ToHashSet();

    // Vehicle surface given by the shader (paint under a clear coat, chrome, glass), None for anything else.
    public VehicleSurface VehicleSurface => VehicleSurfaces.GetValueOrDefault(ShaderHash);

    private static readonly Dictionary<uint, VehicleSurface> VehicleSurfaces = BuildVehicleSurfaces();

    private static Dictionary<uint, VehicleSurface> BuildVehicleSurfaces()
    {
        var finishes = new Dictionary<uint, VehicleSurface>();
        void Add(VehicleSurface finish, params string[] names)
        {
            foreach (var name in names)
            {
                finishes[Joaat.Hash(name)] = finish;
                finishes[Joaat.Hash("gta_" + name)] = finish; // GTA IV's names.
            }
        }
        Add(VehicleSurface.Paint, "vehicle_paint1", "vehicle_paint1_enveff", "vehicle_paint2", "vehicle_paint2_enveff", "vehicle_paint3",
            "vehicle_paint3_enveff", "vehicle_paint3_lvr", "vehicle_paint4", "vehicle_paint4_emissive", "vehicle_paint4_enveff",
            "vehicle_paint5_enveff", "vehicle_paint6", "vehicle_paint6_enveff", "vehicle_paint7", "vehicle_paint7_enveff",
            "vehicle_paint8", "vehicle_paint9", "vehicle_rims1", "vehicle_rims2", "vehicle_lights", "vehicle_lightsemissive",
            "vehicle_lightsemissive_siren", "vehicle_badges");
        Add(VehicleSurface.Chrome, "vehicle_chrome");
        Add(VehicleSurface.Glass, "vehicle_vehglass");
        return finishes;
    }

    // Every texture of the shader, by parameter name hash (DiffuseSampler, BumpSampler...).
    public IReadOnlyDictionary<uint, string> ShaderTextures { get; init; } = EmptyTextures;

    // The shader's matDiffuseColor value (vehicles: which paint colour the part takes), null if it has none.
    public Vector4? DiffuseColor { get; init; }

    private static readonly IReadOnlyDictionary<uint, string> EmptyTextures = new Dictionary<uint, string>();

    // Second colour texture multiplied over the first (grass_fur: DiffuseHfSampler, the patch's large-scale colour),
    // read with TintTexCoords.
    public string? TintTextureName { get; init; }

    public Vector2[]? TintTexCoords { get; init; }

    // The tint texture is laid over the colour as dirt, by its alpha (Red Dead Redemption's layered shaders), instead
    // of multiplying it.
    public bool TintOverlay { get; init; }

    // Shade of the whole object (its ambient occlusion, green channel), read with OcclusionTexCoords: darkens the light
    // of the surroundings, the sun's a little.
    public string? OcclusionTextureName { get; init; }

    public Vector2[]? OcclusionTexCoords { get; init; }

    // Tint palette of the _tnt shaders (TintPaletteSampler): the colour texture is multiplied by the palette's column
    // given by the vertex colour's blue (first row).
    public string? PaletteTextureName { get; init; }

    public bool HasPalette => PaletteTextureName is not null && TintTextureName is null && !IsCharacter;

    // A tint palette always comes last.
    public IReadOnlyList<string?> TextureNames => Terrain is not null
        ? HasPalette ? [DiffuseTextureName, .. Terrain.TextureNames, PaletteTextureName] : [DiffuseTextureName, .. Terrain.TextureNames]
        : OcclusionTextureName is not null ? [DiffuseTextureName, TintTextureName, OcclusionTextureName]
        : TintTextureName is not null ? [DiffuseTextureName, TintTextureName]
        : IsCharacter ? Fur is not null ? [DiffuseTextureName, NormalTextureName, SpecularTextureName, Fur.NoiseTextureName]
            : [DiffuseTextureName, NormalTextureName, SpecularTextureName]
        : HasPalette ? [DiffuseTextureName, PaletteTextureName]
        : [DiffuseTextureName];

    // TextureNames, plus the relief and shine textures of every other mesh that has them (buildings, vehicles, props).
    public IReadOnlyList<string?> TextureNamesWithSurface => Terrain is null && TintTextureName is null && OcclusionTextureName is null
        && !IsCharacter
        && (NormalTextureName is not null || SpecularTextureName is not null)
        ? HasPalette ? [DiffuseTextureName, NormalTextureName, SpecularTextureName, PaletteTextureName]
            : [DiffuseTextureName, NormalTextureName, SpecularTextureName]
        : TextureNames;

    // Shine set by the shader (specularIntensityMult, specularFalloffMult): how bright and how tight the highlights of
    // the specular map are.
    public float SpecularIntensity { get; init; } = 1f;
    public float SpecularFalloff { get; init; } = 100f;

    // Characters: the relief (normal map) and shine (specular map) textures of the shader.
    public string? NormalTextureName => ShaderTextures.GetValueOrDefault(BumpSampler);
    public string? SpecularTextureName => ShaderTextures.GetValueOrDefault(SpecSampler);

    private static readonly uint BumpSampler = Joaat.Hash("BumpSampler");
    private static readonly uint SpecSampler = Joaat.Hash("SpecSampler");
}

// Settings of a fur shader (ped_fur), as stored in the model.
public sealed record FurLook(float Length, int MinLayers, int MaxLayers, float NoiseScale, float SelfShadowMin, float Stiffness,
    float AoBlend, string? NoiseTextureName);

// Ground made of four textures (grass, dirt, rock...) blended per pixel.
public sealed class TerrainBlend
{
    public required string?[] LayerNames { get; init; }

    public string? MaskName { get; init; }

    public TerrainBlendMode Mode { get; init; }

    public required Vector4[] Weights { get; init; }

    public required Vector2[] MaskTexCoords { get; init; }

    // SixLayers: how many times the layers repeat per metre.
    public float DetailScale { get; init; } = 1f;

    public IReadOnlyList<string?> TextureNames => [.. LayerNames, MaskName];
}

// Where the weights of a TerrainBlend come from.
public enum TerrainBlendMode
{
    Mixed,

    VertexOnly,

    MaskOnly,

    // GTA IV: each layer laid over the previous ones by its own weight (Weights x, y, z for layers 1 to 3).
    Layered,

    // Red Dead Redemption: six layers (the colour texture, then LayerNames 0 to 4, laid by the world position times
    // DetailScale) weighed by the red, green and blue of two masks (MaskName, then LayerNames 5, read with
    // MaskTexCoords). Over them, the cliff texture (LayerNames 6, read with TexCoords) by the weight Weights.x.
    SixLayers,
}

// How a vehicle's surface mirrors what is around it (decided by its shader in the game files).
public enum VehicleSurface
{
    None,

    // Paint under a clear coat: sharp reflections and highlights over the colour.
    Paint,

    Chrome,

    Glass,
}

// Whether a mesh gives off its own light (decided by its shader in the game files).
public enum MeshEmission
{
    None,

    Always,

    Night,
}

// How a mesh is combined with what is behind it (decided by its shader in the game files).
public enum MeshBlendMode
{
    Opaque,

    Cutout,

    // Semi-transparent, drawn after the solid meshes: dirt and grime decals laid on walls and ground, glass,
    // alpha-blended details.
    Translucent,

    Water,
}

// Reads 3D models from the game files.
public interface IModelReader
{
    // Reads the models of a .ydr or .yft file (one model, keyed by the file name hash) or of a .ydd drawable
    // dictionary (every model, keyed by name hash).
    IReadOnlyDictionary<uint, ModelData> ReadModels(string path);

    // Same, with the skeleton of another file for the parts attached to a bone (a ped's .ydd takes the skeleton of its
    // .yft); a .ydr given its own path keeps its bones, to be animated.
    IReadOnlyDictionary<uint, ModelData> ReadModels(string path, string? skeletonPath) => ReadModels(path);
}
