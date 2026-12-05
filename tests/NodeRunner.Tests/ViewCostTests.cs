using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Render;

namespace NodeRunner.Tests;

public sealed class ViewCostTests
{
    // A model of "triangles" triangles, whatever the file.
    private sealed class Reader(int triangles) : IModelReader
    {
        public int Reads;

        public IReadOnlyDictionary<uint, ModelData> ReadModels(string path)
        {
            Interlocked.Increment(ref Reads);
            uint hash = Joaat.Hash(Path.GetFileNameWithoutExtension(path));
            var indices = new ushort[triangles * 3];
            return new Dictionary<uint, ModelData>
            {
                [hash] = new()
                {
                    NameHash = hash,
                    Meshes =
                    [
                        new ModelMesh
                        {
                            Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                            Normals = new Vector3[3],
                            TexCoords = new Vector2[3],
                            Colors = new Vector4[3],
                            Indices = indices,
                        },
                    ],
                },
            };
        }
    }

    private static Archetype Archetype(string name) => new()
    {
        NameHash = Joaat.Hash(name), BoundsMin = new Vector3(-1), BoundsMax = new Vector3(1), SphereRadius = 2, LodDistance = 100,
        AssetType = ArchetypeAssetType.Drawable, AssetNameHash = Joaat.Hash(name),
    };

    private static (MapLibrary Maps, ModelCatalog Models) Map(params (string Name, Vector3 Position)[] objects)
    {
        var names = objects.Select(o => o.Name).Distinct().ToList();
        var map = new MapData
        {
            NameHash = Joaat.Hash("cost_map"),
            Entities = [.. objects.Select(o => new MapEntity { ArchetypeHash = Joaat.Hash(o.Name), Position = o.Position, LodDistance = 100 })],
        };
        return (MapLibrary.FromMaps([.. names.Select(Archetype)], [(map, "cost_map.ymap")]),
            ModelCatalog.FromFiles(names.Select(n => $@"test\{n}.ydr"), [], []));
    }

    private static Matrix4x4 LookingNorth()
    {
        var camera = new Camera { Yaw = MathF.PI / 2f };
        return camera.ViewProjection(16f / 9f);
    }

    [Fact]
    public void Counts_the_objects_in_range_and_each_model_once()
    {
        // Two chairs in front, one behind, a table too far to be drawn (100 m).
        var (maps, models) = Map(("chair", new(0, 10, 0)), ("chair", new(2, 10, 0)), ("chair", new(0, -10, 0)), ("table", new(0, 500, 0)));
        var reader = new Reader(12);

        var report = ViewCost.Measure(new ViewCost.Sources(maps, models, reader, null), Vector3.Zero, LookingNorth(), 12, _ => false);

        Assert.Equal(3, report.Objects);
        Assert.Equal(3, report.Detailed);
        Assert.Equal(2, report.InView);
        Assert.Equal(36, report.Triangles);
        Assert.Equal(24, report.InViewTriangles);
        Assert.Equal(1, report.Models);
        Assert.Equal(1, reader.Reads);
        Assert.Equal(0, report.Unmeasured);
        Assert.Equal(0, report.ProjectObjects);
    }

    [Fact]
    public void Objects_of_a_project_map_are_counted_as_the_projects()
    {
        var (maps, models) = Map(("chair", new(0, 10, 0)));

        var report = ViewCost.Measure(new ViewCost.Sources(maps, models, new Reader(5), null), Vector3.Zero, LookingNorth(), 12, _ => true);

        Assert.Equal(1, report.ProjectObjects);
        Assert.Equal(5, report.ProjectTriangles);
    }

    [Fact]
    public void An_object_without_model_file_is_counted_but_not_measured()
    {
        var (maps, _) = Map(("chair", new(0, 10, 0)));

        var report = ViewCost.Measure(new ViewCost.Sources(maps, ModelCatalog.FromFiles([], [], []), new Reader(5), null), Vector3.Zero,
            LookingNorth(), 12, _ => false);

        Assert.Equal(1, report.Objects);
        Assert.Equal(1, report.Unmeasured);
        Assert.Equal(0, report.Triangles);
    }
}
