using System.Diagnostics;
using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Render;

namespace NodeRunner.Tests;

// The reading threads of the map's models on the software renderer, held at a controlled point: a model read for a
// map that was replaced meanwhile, or while the layer closes, is released where it is made.
[Collection(nameof(RenderCollection))]
public sealed class ModelLayerTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly SoftwareDevice _gpu = new();
    private readonly ModelRenderer _renderer;

    public ModelLayerTests() => _renderer = new ModelRenderer(_gpu.Device, _gpu.Context);

    public void Dispose()
    {
        _renderer.Dispose();
        _gpu.Dispose();
    }

    // Reads a triangle.
    private sealed class TriangleReader : IModelReader
    {
        public IReadOnlyDictionary<uint, ModelData> ReadModels(string path)
        {
            uint hash = Joaat.Hash(Path.GetFileNameWithoutExtension(path));
            return new Dictionary<uint, ModelData> { [hash] = Triangle(hash) };
        }
    }

    // Holds a reading thread once its model is on the GPU, until let through.
    private sealed class Hold
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Release = new();
        public int Count;

        public void Reached(ModelLocation location)
        {
            Interlocked.Increment(ref Count);
            Entered.Set();
            Release.Wait(Wait);
        }
    }

    private static ModelData Triangle(uint hash) => new()
    {
        NameHash = hash,
        BoundsMin = new Vector3(-1),
        BoundsMax = new Vector3(1),
        Meshes =
        [
            new ModelMesh
            {
                Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                TexCoords = new Vector2[3],
                Colors = [Vector4.One, Vector4.One, Vector4.One],
                Indices = [0, 1, 2],
            },
        ],
    };

    // One object of model "name" in front of the camera.
    private static (MapLibrary Maps, ModelCatalog Models) Map(string name) => Map((name, new Vector3(0, 5, 0)));

    private static (MapLibrary Maps, ModelCatalog Models) Map(params (string Name, Vector3 Position)[] objects)
    {
        var archetypes = objects.Select(o => Archetype(o.Name)).ToList();
        var map = new MapData
        {
            NameHash = Joaat.Hash(objects[0].Name + "_map"),
            Entities = [.. objects.Select(o => new MapEntity { ArchetypeHash = Joaat.Hash(o.Name), Position = o.Position, LodDistance = 100 })],
        };
        return (MapLibrary.FromMaps(archetypes, [(map, objects[0].Name + ".ymap")]),
            ModelCatalog.FromFiles(objects.Select(o => $@"test\{o.Name}.ydr"), [], []));
    }

    private static Archetype Archetype(string name)
    {
        uint hash = Joaat.Hash(name);
        return new Archetype
        {
            NameHash = hash, BoundsMin = new Vector3(-1), BoundsMax = new Vector3(1), SphereRadius = 2, LodDistance = 100,
            AssetType = ArchetypeAssetType.Drawable, AssetNameHash = hash,
        };
    }

    private void Update(ModelLayer layer, (MapLibrary Maps, ModelCatalog Models) map, IModelReader reader, Vector3 camera = default) =>
        layer.Update(map.Maps, map.Models, reader, () => null, _renderer, camera, 1f, 12, enabled: true);

    // Frames until condition holds.
    private void Frames(ModelLayer layer, (MapLibrary, ModelCatalog) map, IModelReader reader, Func<bool> condition, Vector3 camera = default)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Wait, "timed out");
            Update(layer, map, reader, camera);
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void AModelReadForAReplacedMapIsReleasedWhereItIsMade()
    {
        var reader = new TriangleReader();
        var hold = new Hold();
        var layer = new ModelLayer { Prepared = hold.Reached };
        var first = Map("first");
        var second = Map("second");

        Frames(layer, first, reader, () => hold.Entered.IsSet);
        // Another map while the first one's model is being read (a project opened, a teleport to another game).
        Update(layer, second, reader);
        hold.Release.Set();
        Frames(layer, second, reader, () => layer.LoadedModelCount == 1 && layer.DroppedResults == 1);
        Assert.Equal(0, layer.PendingModelCount);
        Assert.True(layer.GpuBytes > 0);

        layer.Dispose();
        Assert.Equal(0, layer.LoadedModelCount);
        Assert.Equal(0, layer.GpuBytes);
    }

    [Fact]
    public void AfterATeleportTheModelOfThePlaceLeftIsNotKept()
    {
        var reader = new TriangleReader();
        var hold = new Hold();
        var layer = new ModelLayer { Prepared = hold.Reached };
        var far = new Vector3(5000, 0, 0);
        var map = Map(("here", new Vector3(0, 5, 0)), ("there", far + new Vector3(0, 5, 0)));

        Frames(layer, map, reader, () => hold.Entered.IsSet);
        // Far away while the model of the place left is on its way: no longer wanted, the one there is read instead.
        Frames(layer, map, reader, () => Volatile.Read(ref hold.Count) == 2, far);
        Assert.Equal(1, layer.PendingModelCount);
        hold.Release.Set();
        Frames(layer, map, reader, () => layer.LoadedModelCount == 1 && layer.DroppedResults == 1, far);
        Assert.Equal(0, layer.PendingModelCount);
        layer.Dispose();
        Assert.Equal(0, layer.GpuBytes);
    }

    [Fact]
    public void ClosingWaitsForTheModelInHandAndReleasesIt()
    {
        var reader = new TriangleReader();
        var hold = new Hold();
        var layer = new ModelLayer { Prepared = hold.Reached };
        var map = Map("closing");

        Frames(layer, map, reader, () => hold.Entered.IsSet);
        var closing = Task.Run(layer.Dispose);
        // The renderer must not go while a reading thread may still put a model on the GPU.
        Assert.False(closing.Wait(TimeSpan.FromMilliseconds(300)));
        hold.Release.Set();
        Assert.True(closing.Wait(Wait));
        Assert.Equal(1, layer.DroppedResults);
        Assert.Equal(0, layer.LoadedModelCount);
        Assert.Equal(0, layer.GpuBytes);
    }

    [Fact]
    public void ALowMemoryBudgetStillLoadsTheModelsInView()
    {
        var reader = new TriangleReader();
        var layer = new ModelLayer { MemoryBudget = () => 1 };
        var map = Map("budget");

        Frames(layer, map, reader, () => layer.LoadedModelCount == 1 && layer.MemoryLimit == 1);
        Assert.Equal(0, layer.PendingModelCount);
        layer.Dispose();
        Assert.Equal(0, layer.GpuBytes);
    }
}
