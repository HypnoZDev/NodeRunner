using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    public const int MaxNavCorners = 12;

    // Corners clicked for a new navmesh polygon (navmesh tool), or null when not drawing one.
    public List<Vector3>? NavDraw { get; set; }

    // Deletes the selected navmesh polygons; the sides of the polygons around them then lead nowhere.
    public void DeleteNavPolygons(NavMeshLayer layer)
    {
        var selection = SelectedNavPolygons.ToList();
        if (selection.Count == 0)
            return;
        if (selection.Any(layer.HasSpecialLink))
        {
            Notify(L("Un de ces polygones porte un passage spécial du jeu (échelle, saut...) : il ne peut pas être supprimé."), warning: true);
            return;
        }
        var deleted = new List<(NavMeshPolygonRef, bool, int)>();
        var added = new List<(NavMeshPolygonRef, NavMeshAddedPolygon?, int)>();
        foreach (var polygon in selection)
        {
            if (NavMeshCatalog.KeyOf(polygon.Tile) is not { } key || layer.FactsOf(key) is not { } facts)
            {
                Notify(L("Certains polygones sont dans des tuiles qui ne sont plus chargées (trop loin) : approche la caméra."), warning: true);
                return;
            }
            if (polygon.Polygon < facts.BasePolygons)
                deleted.Add((polygon, true, facts.BasePolygons));
            else
                added.Add((polygon, null, facts.BasePolygons));
        }
        string description = selection.Count == 1 ? L("navmesh : supprimer un polygone") : L($"navmesh : supprimer {selection.Count} polygones");
        Apply(new NavMeshShapeEdit(NavMeshEdits, description, new NavMeshShapeEdit.Change { Deleted = deleted, Added = added }));
        SelectNavPolygons([], CollisionSelectMode.Replace);
    }

    // A new navmesh polygon on these corners (seen from above: convex, in one tile); its sides shared with the polygons
    // around, in this tile or the one next to it, are joined both ways. Null and a notice when it cannot be made.
    public NavMeshPolygonRef? AddNavPolygon(NavMeshLayer layer, IReadOnlyList<Vector3> corners)
    {
        if (NavPolygonProblem(corners) is { } problem)
        {
            Notify(problem, warning: true);
            return null;
        }
        var points = corners.ToList();
        if (SignedArea(points) < 0)
            points.Reverse();
        var centre = points.Aggregate(Vector3.Zero, (a, b) => a + b) / points.Count;
        var key = NavMeshCatalog.TileAt(new Vector2(centre.X, centre.Y));
        if (!layer.Exists(key))
        {
            Notify(L("Pas de tuile de navmesh du jeu à cet endroit : le navmesh ne peut pas y être étendu."), warning: true);
            return null;
        }
        if (layer.FactsOf(key) is not { } tile)
        {
            Notify(L("La tuile n'est pas encore chargée : approche la caméra, puis recommence."), warning: true);
            return null;
        }
        const float Margin = 0.01f;
        if (points.Any(p => p.X < tile.Min.X - Margin || p.X > tile.Max.X + Margin || p.Y < tile.Min.Y - Margin || p.Y > tile.Max.Y + Margin))
        {
            Notify(L("Un polygone ne peut pas dépasser le bord de sa tuile de 150 m : fais-en un de chaque côté."), warning: true);
            return null;
        }

        var vertices = new List<int>();
        var newVertices = new List<(NavMeshVertexRef, Vector3?)>();
        int nextVertex = NavMeshEdits.NextVertex(tile.Name, tile.BaseVertices);
        foreach (var p in points)
        {
            var at = new Vector3(Math.Clamp(p.X, tile.Min.X, tile.Max.X), Math.Clamp(p.Y, tile.Min.Y, tile.Max.Y), p.Z);
            if (layer.VertexAt(tile.Name, at) is { } existing)
            {
                vertices.Add(existing);
                continue;
            }
            newVertices.Add((new NavMeshVertexRef(tile.Name, nextVertex), at));
            vertices.Add(nextVertex++);
        }
        var polygon = new NavMeshPolygonRef(tile.Name, NavMeshEdits.NextPolygon(tile.Name, tile.BasePolygons));
        var flags = layer.FlagsNear(tile.Name, centre) ?? new NavMeshPolygonFlags(0, 0, 0);
        flags = flags with { Flags2 = flags.Flags2 & 0xFFFF0000u };

        var links = new List<(NavMeshEdgeRef, NavMeshLinkTarget?)>();
        for (int k = 0; k < points.Count; k++)
        {
            foreach (var side in layer.SidesBetween(points[k], points[(k + 1) % points.Count]))
            {
                if (links.Count(l => l.Item1.Polygon == polygon.Polygon && l.Item1.Corner == k) == 0)
                    links.Add((new NavMeshEdgeRef(tile.Name, polygon.Polygon, k), new NavMeshLinkTarget(side.Tile, side.Polygon)));
                links.Add((side, new NavMeshLinkTarget(tile.Name, polygon.Polygon)));
            }
        }
        var change = new NavMeshShapeEdit.Change
        {
            Added = [(polygon, new NavMeshAddedPolygon(vertices, flags), tile.BasePolygons)],
            Vertices = newVertices,
            Links = links,
        };
        Apply(new NavMeshShapeEdit(NavMeshEdits, L("navmesh : ajouter un polygone"), change));
        SelectNavPolygons([polygon], CollisionSelectMode.Replace);
        return polygon;
    }

    // Why corners cannot make a navmesh polygon, or null.
    public static string? NavPolygonProblem(IReadOnlyList<Vector3> corners)
    {
        if (corners.Count < 3)
            return L("Il faut au moins 3 coins.");
        if (corners.Count > MaxNavCorners)
            return L($"Au plus {MaxNavCorners} coins par polygone.");
        float area = SignedArea(corners);
        if (MathF.Abs(area) < 0.05f)
            return L("Polygone trop petit ou tout plat vu de dessus.");
        float sign = MathF.Sign(area);
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            var c = corners[(i + 2) % corners.Count];
            float cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (cross * sign < -1e-3f)
                return L("Le polygone doit être convexe vu de dessus (aucun coin rentrant) : coupe-le en plusieurs.");
        }
        return null;
    }

    private static float SignedArea(IReadOnlyList<Vector3> corners)
    {
        float sum = 0;
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum / 2f;
    }
}
