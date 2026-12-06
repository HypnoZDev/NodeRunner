using System.Numerics;
using NodeRunner.Data.Collisions;
using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// One collision file (.ybn) of the game touched by deleted buildings: the polygons to remove, and the removed
// triangles in world positions (for the preview in the 3D view).
public sealed record CollisionFileCut(CollisionFile File, IReadOnlySet<int> Polygons, IReadOnlyList<Vector3> Triangles)
{
    public string FileName => Path.GetFileName(File.Path);
    public int TriangleCount => Triangles.Count / 3;
}

// Removes the collision of deleted buildings: finds the map collision files around each one (standard, vehicles "hi@"
// and "ma@" versions) and their polygons inside the building.
public static class CollisionRemoval
{
    private static readonly CollisionKind[] Kinds = Enum.GetValues<CollisionKind>();

    // Objects lower than this (ground slabs, decals) keep their collision: it is the ground people walk on.
    public const float MinHeight = 3f;

    // The space of a deleted object, or null without a model box.
    public static CutVolume? VolumeOf(MapEntity entity, Archetype? archetype, bool removeGround = false)
    {
        if (archetype is null || archetype.BoundsMin == archetype.BoundsMax)
            return null;
        bool flat = (archetype.BoundsMax.Z - archetype.BoundsMin.Z) * entity.Scale.Z < MinHeight;
        if (flat && !removeGround)
            return null;
        return Matrix4x4.Invert(entity.Transform, out var toLocal)
            ? new CutVolume(toLocal, archetype.BoundsMin, archetype.BoundsMax, IncludesGround: flat)
            : null;
    }

    // The collision of moved objects, moved with them: the polygons inside each object's box where it was (as for a
    // deletion: not the ground under it, nothing for objects lower than MinHeight, nor inside interiors), taken from the
    // collision as it is now (earlier changes applied), moved by the object's own move. One move per file.
    public static List<(string Path, CollisionMove Move)> Follow(CollisionCatalog catalog, CollisionEdits edits,
        IEnumerable<(MapEntity Entity, Archetype? Archetype, Placement Before, Placement After)> moved, List<string> errors)
    {
        var items = new List<(CutVolume Volume, Matrix4x4 Move, Vector3 Min, Vector3 Max)>();
        foreach (var (entity, archetype, before, after) in moved)
        {
            if (entity.Interior is not null || entity.IsInterior || archetype is null || archetype.BoundsMin == archetype.BoundsMax
                || (archetype.BoundsMax.Z - archetype.BoundsMin.Z) * before.Scale.Z < MinHeight
                || !Matrix4x4.Invert(before.Transform, out var toLocal))
                continue;
            var move = toLocal * after.Transform;
            if (move.IsIdentity)
                continue;
            var (min, max) = Box(archetype.BoundsMin, archetype.BoundsMax, before.Transform);
            items.Add((new CutVolume(toLocal, archetype.BoundsMin, archetype.BoundsMax, IncludesGround: false), move, min, max));
        }
        if (items.Count == 0)
            return [];

        var files = new HashSet<CollisionFile>();
        var areaMin = new Vector2(float.MaxValue);
        var areaMax = new Vector2(float.MinValue);
        foreach (var item in items)
        {
            areaMin = Vector2.Min(areaMin, new Vector2(item.Min.X, item.Min.Y));
            areaMax = Vector2.Max(areaMax, new Vector2(item.Max.X, item.Max.Y));
            foreach (var kind in Kinds)
                files.UnionWith(catalog.FilesIn(item.Min - new Vector3(CollisionCut.Margin), item.Max + new Vector3(CollisionCut.Margin), kind));
        }
        var meshes = new Dictionary<CollisionFile, CollisionMesh>();
        // A file made by NodeRunner holds only shapes added by hand: they stay where they were put.
        foreach (var file in files.Where(f => !f.IsInterior && !edits.IsCreated(f.Path)))
        {
            try
            {
                if (catalog.Read(file) is { } mesh)
                    meshes[file] = edits.Apply(file.Path, mesh);
            }
            catch (InvalidDataException ex)
            {
                errors.Add($"{Path.GetFileName(file.Path)} : {ex.Message}");
            }
        }
        var ground = new Dictionary<CollisionKind, FlatSurfaces>();
        foreach (var (file, mesh) in meshes)
        {
            if (!ground.TryGetValue(file.Kind, out var surfaces))
                ground[file.Kind] = surfaces = new FlatSurfaces();
            surfaces.Add(mesh, Matrix4x4.Identity, areaMin, areaMax);
        }

        var result = new List<(string Path, CollisionMove Move)>();
        foreach (var (file, mesh) in meshes.OrderBy(m => m.Key.Path, StringComparer.OrdinalIgnoreCase))
        {
            // A polygon goes with the first object holding it.
            var taken = new HashSet<int>();
            foreach (var item in items)
            {
                var polygons = CollisionCut.Select(mesh, Matrix4x4.Identity, [item.Volume], ground[file.Kind]);
                polygons.ExceptWith(taken);
                if (polygons.Count == 0)
                    continue;
                taken.UnionWith(polygons);
                result.Add((file.Path, CollisionMove.Of(polygons, item.Move)));
            }
        }
        return result;
    }

    private static (Vector3 Min, Vector3 Max) Box(Vector3 min, Vector3 max, Matrix4x4 transform)
    {
        var resultMin = new Vector3(float.MaxValue);
        var resultMax = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var p = Vector3.Transform(new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z), transform);
            resultMin = Vector3.Min(resultMin, p);
            resultMax = Vector3.Max(resultMax, p);
        }
        return (resultMin, resultMax);
    }

    // The files to rewrite for these deleted objects, sorted by name.
    public static List<CollisionFileCut> Plan(CollisionCatalog catalog, IEnumerable<(MapEntity Entity, Archetype? Archetype)> removed,
        List<string> errors, bool removeGround = false)
    {
        // Volumes grouped by file: a building can lie across two files, a file can hold several buildings.
        var byFile = new Dictionary<CollisionFile, List<CutVolume>>();
        var areaMin = new Vector2(float.MaxValue);
        var areaMax = new Vector2(float.MinValue);
        foreach (var (entity, archetype) in removed)
        {
            if (VolumeOf(entity, archetype, removeGround) is not { } volume || GroundSnap.WorldBox(entity, archetype) is not var (min, max))
                continue;
            areaMin = Vector2.Min(areaMin, new Vector2(min.X, min.Y));
            areaMax = Vector2.Max(areaMax, new Vector2(max.X, max.Y));
            foreach (var kind in Kinds)
            {
                foreach (var file in catalog.FilesIn(min, max, kind))
                {
                    if (!byFile.TryGetValue(file, out var volumes))
                        byFile[file] = volumes = new List<CutVolume>();
                    volumes.Add(volume);
                }
            }
        }

        var meshes = new Dictionary<CollisionFile, CollisionMesh>();
        foreach (var file in byFile.Keys)
        {
            try
            {
                if (catalog.Read(file) is { } mesh)
                    meshes[file] = mesh;
            }
            catch (InvalidDataException ex)
            {
                errors.Add($"{Path.GetFileName(file.Path)} : {ex.Message}");
            }
        }

        // Flat surfaces of the area, per kind: the ground under a building is often in another file (the road's).
        // Map collision files are in world positions.
        var ground = new Dictionary<CollisionKind, FlatSurfaces>();
        foreach (var (file, mesh) in meshes)
        {
            if (!ground.TryGetValue(file.Kind, out var surfaces))
                ground[file.Kind] = surfaces = new FlatSurfaces();
            surfaces.Add(mesh, Matrix4x4.Identity, areaMin, areaMax);
        }

        var cuts = new List<CollisionFileCut>();
        foreach (var (file, mesh) in meshes)
        {
            var polygons = CollisionCut.Select(mesh, Matrix4x4.Identity, byFile[file], ground[file.Kind]);
            if (polygons.Count == 0)
                continue;
            var triangles = new List<Vector3>();
            for (int t = 0; t < mesh.TriangleCount; t++)
            {
                if (!polygons.Contains(mesh.Polygons[t]))
                    continue;
                for (int k = 0; k < 3; k++)
                    triangles.Add(mesh.Vertices[mesh.Indices[t * 3 + k]]);
            }
            cuts.Add(new CollisionFileCut(file, polygons, triangles));
        }
        cuts.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName));
        return cuts;
    }
}
