using System.Collections.Concurrent;
using System.Numerics;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// What the game has to load around a camera position, with its own draw distances (multiplier 1): objects, triangles,
// models and textures, and the share of them that comes from the project (its own maps, or models and textures it
// adds). Reads every model and texture dictionary involved, so it runs in the background.
internal static class ViewCost
{
    public sealed record Sources(MapLibrary Maps, ModelCatalog Models, IModelReader Reader, TextureResolver? Textures);

    public sealed record Report
    {
        public Vector3 Camera { get; init; }
        public int Hour { get; init; }

        // All of them, then those of the project (placed by one of its maps or drawn with a model it adds).
        public int Objects { get; init; }
        public int ProjectObjects { get; init; }
        public int Detailed { get; init; }
        public int Simplified { get; init; }
        public int InView { get; init; }

        // The objects themselves, to tell what loads and unloads between two places.
        public IReadOnlySet<MapEntity> Shown { get; init; } = new HashSet<MapEntity>();

        // Triangles of each object's most detailed model.
        public long Triangles { get; init; }
        public long ProjectTriangles { get; init; }
        public long InViewTriangles { get; init; }

        public int Models { get; init; }
        public int ProjectModels { get; init; }

        // Different textures (each counted once however many models use it) and their size with every mip level.
        public int Textures { get; init; }
        public int ProjectTextures { get; init; }
        public long TextureBytes { get; init; }
        public long ProjectTextureBytes { get; init; }

        // Models with no file, locked by Asset Escrow or unreadable: counted as objects, not measured.
        public int Unmeasured { get; init; }

        public TimeSpan Took { get; init; }
    }

    // Textures[i] weighs Sizes[i] bytes (the texture data itself is not kept).
    private sealed record ModelCost(long Triangles, TextureKey[] Textures, long[] Sizes);

    // progress(done, total): models read so far.
    public static Report Measure(Sources sources, Vector3 camera, Matrix4x4 viewProjection, int hour, Func<MapData, bool> isProjectMap,
        Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var maps = sources.Maps;
        var entities = LodSelector.Select(maps, camera, 1f, hour);

        var located = new List<(MapEntity Entity, Archetype? Archetype, ModelLocation? Location)>(entities.Count);
        foreach (var entity in entities)
        {
            var archetype = maps.GetArchetype(entity.ArchetypeHash);
            located.Add((entity, archetype, archetype is null ? null : sources.Models.Locate(archetype)));
        }

        var locations = located.Where(l => l.Location is not null).Select(l => l.Location!.Value).Distinct().ToList();
        var costs = new ConcurrentDictionary<ModelLocation, ModelCost?>();
        var files = new RecentFileCache<IReadOnlyDictionary<uint, ModelData>>(16);
        int done = 0;
        progress?.Invoke(0, locations.Count);
        // Grouped by file: the models of a .ydd are read together.
        var groups = locations.GroupBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToList();
        Parallel.ForEach(groups, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 4) },
            group =>
            {
                foreach (var location in group)
                {
                    costs[location] = Read(sources, files, location);
                    progress?.Invoke(Interlocked.Increment(ref done), locations.Count);
                }
            });
        cancel.ThrowIfCancellationRequested();

        var frustum = new Frustum(viewProjection);
        int objects = 0, projectObjects = 0, detailed = 0, simplified = 0, inView = 0, unmeasured = 0;
        long triangles = 0, projectTriangles = 0, inViewTriangles = 0;
        foreach (var (entity, archetype, location) in located)
        {
            objects++;
            if (entity.LodLevel is LodLevel.Hd or LodLevel.OrphanHd)
                detailed++;
            else
                simplified++;
            var map = entity.Map ?? entity.Interior?.Map;
            bool ours = map is not null && isProjectMap(map) || location is { } l && GameContent.IsLooseFile(l.Path);
            if (ours)
                projectObjects++;

            long count = location is { } at && costs.GetValueOrDefault(at) is { } cost ? cost.Triangles : -1;
            if (count < 0)
            {
                unmeasured++;
                count = 0;
            }
            triangles += count;
            if (ours)
                projectTriangles += count;
            if (archetype is not null)
            {
                var transform = entity.Transform;
                var center = Vector3.Transform(archetype.SphereCenter, transform);
                float radius = archetype.SphereRadius * MathF.Max(entity.Scale.X, entity.Scale.Z);
                if (frustum.Intersects(center, radius))
                {
                    inView++;
                    inViewTriangles += count;
                }
            }
        }

        // Each texture once, however many models use it.
        var sizes = new Dictionary<TextureKey, long>();
        foreach (var cost in costs.Values)
        {
            if (cost is null)
                continue;
            for (int i = 0; i < cost.Textures.Length; i++)
                sizes.TryAdd(cost.Textures[i], cost.Sizes[i]);
        }
        int projectModels = locations.Count(l => GameContent.IsLooseFile(l.Path));
        var projectTextures = sizes.Where(t => GameContent.IsLooseFile(t.Key.Source)).ToList();

        return new Report
        {
            Camera = camera,
            Hour = hour,
            Shown = new HashSet<MapEntity>(entities, ReferenceEqualityComparer.Instance),
            Objects = objects,
            ProjectObjects = projectObjects,
            Detailed = detailed,
            Simplified = simplified,
            InView = inView,
            Triangles = triangles,
            ProjectTriangles = projectTriangles,
            InViewTriangles = inViewTriangles,
            Models = locations.Count,
            ProjectModels = projectModels,
            Textures = sizes.Count,
            ProjectTextures = projectTextures.Count,
            TextureBytes = sizes.Values.Sum(),
            ProjectTextureBytes = projectTextures.Sum(t => t.Value),
            Unmeasured = unmeasured,
            Took = clock.Elapsed,
        };
    }

    private static ModelCost? Read(Sources sources, RecentFileCache<IReadOnlyDictionary<uint, ModelData>> files, ModelLocation location)
    {
        ModelData? model;
        try
        {
            model = files.Get(location.Path, sources.Reader.ReadModels).GetValueOrDefault(location.ModelHash);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return null; // Locked by Asset Escrow or damaged: left unmeasured.
        }
        if (model is null)
            return null;

        var keys = new List<TextureKey>();
        var sizes = new List<long>();
        if (sources.Textures is { } resolver)
        {
            var seen = new HashSet<TextureKey>();
            foreach (var mesh in resolver.Resolve(location, model, [], surfaces: true))
            {
                foreach (var texture in mesh)
                {
                    if (texture is { Data: { } data } && seen.Add(texture.Key))
                    {
                        keys.Add(texture.Key);
                        sizes.Add(data.Data.LongLength);
                    }
                }
            }
        }
        return new ModelCost(model.TriangleCount, [.. keys], [.. sizes]);
    }
}
