using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using NodeRunner.Render;

namespace NodeRunner.App.World;

// The object of a merge conflict being looked at, shown in each version: the game's, ours (the real object, unless
// deleted here) and the other resource's (unless deleted there).
internal sealed class MergeGhosts : IDisposable
{
    private readonly PreviewModel _ghost = new();
    private uint _modelHash;

    public MergeConflict? Shown { get; private set; }
    public Vector3 BoundsMin { get; private set; }
    public Vector3 BoundsMax { get; private set; }
    public GpuModel? Model => _ghost.Model;

    public readonly record struct Version(MergeChoice Choice, Placement? Placement, bool IsRealObject);

    public void Show(MergeConflict? conflict, WorldLoader world)
    {
        Shown = conflict is { CanChoose: true } ? conflict : null;
        if (Shown is null)
        {
            _ghost.Close();
            _modelHash = 0;
            return;
        }
        if (Shown.ArchetypeHash == _modelHash)
            return;
        _modelHash = Shown.ArchetypeHash;
        if (world.Maps?.GetArchetype(_modelHash) is not { } archetype)
        {
            _ghost.Close();
            return;
        }
        BoundsMin = archetype.BoundsMin;
        BoundsMax = archetype.BoundsMax;
        string name = world.Names?.Describe(_modelHash) ?? $"0x{_modelHash:X8}";
        if (archetype.Kind != ArchetypeKind.Interior && world.Models?.Locate(archetype) is { } location)
            _ghost.Open(new ViewerItem(name, ViewerKind.Object, location), world);
        else
            _ghost.Close();
    }

    // Each version: where it stands, null when that side deleted the object.
    public IReadOnlyList<Version> Versions()
    {
        if (Shown is not { Ours: { } ours } conflict)
            return [];
        return
        [
            new(MergeChoice.Game, conflict.Game, false),
            new(MergeChoice.Ours, ours.IsDeleted ? null : Placement.Of(ours), !ours.IsDeleted),
            new(MergeChoice.Theirs, conflict.Theirs, false),
        ];
    }

    public static Matrix4x4 Transform(Placement placement) =>
        Matrix4x4.CreateScale(placement.Scale) * Matrix4x4.CreateFromQuaternion(placement.Orientation) * Matrix4x4.CreateTranslation(placement.Position);

    // A point and a radius taking in every version, for the camera.
    public (Vector3 Center, float Radius)? Frame()
    {
        var points = Versions().Where(v => v.Placement is not null).Select(v => v.Placement!.Value.Position).ToList();
        if (points.Count == 0)
            return null;
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        float size = (BoundsMax - BoundsMin).Length();
        return ((min + max) * 0.5f, Math.Max(10f, (max - min).Length() * 0.5f + size));
    }

    public void Update(ModelRenderer renderer)
    {
        if (Shown is not null)
            _ghost.Update(renderer);
    }

    public void Dispose() => _ghost.Dispose();
}
