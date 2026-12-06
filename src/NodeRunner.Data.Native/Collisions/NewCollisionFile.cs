using System.Numerics;
using NodeRunner.Data.Collisions;

namespace NodeRunner.Data.Native.Collisions;

// A map collision file made from nothing (world space): one geometry with a search tree holding the triangles, boxes,
// spheres and capsules, under a composite with the flags most of the game's map files have (everything collides with
// it: people, vehicles, objects, bullets, the camera).
public static class NewCollisionFile
{
    private const uint MapTypes = 0x3E;         // MAP_WEAPON, MAP_DYNAMIC, MAP_ANIMAL, MAP_COVER, MAP_VEHICLE
    private const uint CollidesWith = 0x07F3BEC0;

    // The complete .ybn (RSC7), or null when there is nothing to put in it.
    public static byte[]? Build(IReadOnlyList<PlacedTriangle> shapes)
    {
        if (shapes.Count == 0)
            return null;
        var points = shapes.SelectMany(PointsOf).ToList();
        var min = points.Aggregate(new Vector3(float.MaxValue), Vector3.Min);
        var max = points.Aggregate(new Vector3(float.MinValue), Vector3.Max);
        var center = (min + max) * 0.5f;

        var geometry = new XmlBound
        {
            Type = XmlBound.GeometryBvh,
            GeometryCenter = center,
            Margin = 0.005f,
            UnkFloat1 = 7.6296274E-08f,
            UnkFloat2 = 0.0025f,
            Flags1 = MapTypes,
            Flags2 = CollidesWith,
        };
        // One material entry per material and options pair.
        var entries = new Dictionary<(byte, ushort), int>();
        foreach (var shape in shapes)
        {
            if (!entries.TryGetValue((shape.Material, shape.Flags), out int entry))
            {
                if (entries.Count == 255)
                    throw new InvalidDataException("Trop de matériaux différents dans ce fichier de collision (255 au plus).");
                entries[(shape.Material, shape.Flags)] = entry = entries.Count;
                geometry.Materials.Add((shape.Material | (uint)(shape.Flags & 0xFF) << 24, (uint)(shape.Flags >> 8) & 0xFF));
            }
            int first = geometry.Vertices.Count;
            geometry.Vertices.AddRange(PointsOf(shape).Select(p => p - center));
            var polygon = new XmlPolygon { Material = entry, V1 = first, V2 = first + 1, V3 = first + 2, V4 = first + 3, Radius = shape.Radius };
            polygon.Kind = shape.Shape switch
            {
                CollisionShape.Box => XmlPolygon.Box,
                CollisionShape.Sphere => XmlPolygon.Sphere,
                CollisionShape.Capsule => XmlPolygon.Capsule,
                _ => XmlPolygon.Triangle,
            };
            geometry.Polygons.Add(polygon);
        }
        var root = new XmlBound { Type = XmlBound.Composite, Margin = 0.005f, Children = [geometry] };
        return YbnBuilder.Build(root);
    }

    private static Vector3[] PointsOf(PlacedTriangle t) => t.Shape switch
    {
        CollisionShape.Box => [t.A, t.B, t.C, t.D],
        CollisionShape.Sphere => [t.A],
        CollisionShape.Capsule => [t.A, t.B],
        _ => [t.A, t.B, t.C],
    };
}
