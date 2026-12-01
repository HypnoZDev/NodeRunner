using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// Placing a prop with the mouse: its model follows the mouse over the 3D view (a "ghost"), each click adds one, the
// wheel or a key turns it, Escape ends.
internal sealed class PropPlacement : IDisposable
{
    private readonly PreviewModel _ghost = new();

    public uint ArchetypeHash { get; private set; }
    public bool IsActive => ArchetypeHash != 0;
    public string Name { get; private set; } = "";
    public Vector3 BoundsMin { get; private set; }
    public Vector3 BoundsMax { get; private set; }

    // Turn when standing on a floor (front towards the camera when started) and the user's rotation added to it.
    public float FloorYaw { get; set; }
    public float Turn { get; set; }

    // Where it would go now (null: the mouse is not over a surface of the 3D view).
    public PlacementPose? Pose { get; set; }

    // Objects added since the start, selected at the end.
    public List<MapEntity> Placed { get; } = [];

    // Extending a row (fence, wall...): the module the copies start from, the last one added; null for a single prop.
    public MapEntity? RowFrom { get; set; }
    public bool IsRow => RowFrom is not null;
    public bool FollowSlope { get; set; } = true;

    // Where a click would put the row's copies now (null: the mouse is not over the 3D view).
    public RowPlacement.Layout? Row { get; set; }

    public GpuModel? Model => _ghost.Model;

    public void Start(uint archetypeHash, string name, Archetype archetype, ViewerItem? model, WorldLoader world, float floorYaw)
    {
        ArchetypeHash = archetypeHash;
        Name = name;
        BoundsMin = archetype.BoundsMin;
        BoundsMax = archetype.BoundsMax;
        FloorYaw = floorYaw;
        Turn = 0f;
        Pose = null;
        RowFrom = null;
        Row = null;
        Placed.Clear();
        if (model is not null)
            _ghost.Open(model, world);
        else
            _ghost.Close();
    }

    public void Stop()
    {
        ArchetypeHash = 0;
        Pose = null;
        RowFrom = null;
        Row = null;
        _ghost.Close();
    }

    public void Update(ModelRenderer renderer)
    {
        if (IsActive)
            _ghost.Update(renderer);
    }

    public void Dispose() => _ghost.Dispose();
}
