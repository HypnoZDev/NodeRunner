using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.NavMeshes;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    private const int MaxRemadePolygons = 800;
    private const float MaxRemadeSize = 300f;

    private sealed record NavGeneration(
        Task<List<GeneratedPolygon>> Work,
        CancellationTokenSource Cancel,
        int Revision,
        List<NavMeshPolygonRef> Replaced,
        List<NavMeshPolygonFlags> Flags,
        List<(NavMeshEdgeRef Side, Vector3 A, Vector3 B)> Around);

    private NavGeneration? _navGeneration;

    public bool IsMakingNavMesh => _navGeneration is not null;

    // Replaces the selected navmesh polygons with polygons made from the collisions under them (ground, new buildings and
    // props of the project), joined to the polygons around. Worked out in the background; FinishNavGeneration applies it.
    public void RemakeNavPolygons(NavMeshLayer layer)
    {
        if (_navGeneration is not null)
            return;
        if (PlayGame is not { } game || World.Collisions is null)
        {
            Notify(L("Les collisions ne sont pas encore chargées."), warning: true);
            return;
        }
        var selection = SelectedNavPolygons.ToList();
        if (selection.Count == 0)
            return;
        if (selection.Count > MaxRemadePolygons)
        {
            Notify(L($"Au plus {MaxRemadePolygons} polygones à la fois : choisis une zone plus petite."), warning: true);
            return;
        }
        if (selection.Any(layer.HasSpecialLink))
        {
            Notify(L("Un de ces polygones porte un passage spécial du jeu (échelle, saut...) : il ne peut pas être refait."), warning: true);
            return;
        }
        var region = new List<IReadOnlyList<Vector3>>();
        var flags = new List<NavMeshPolygonFlags>();
        var shownFlags = layer.FlagsOf(selection).ToDictionary(f => f.Polygon, f => f.Shown);
        foreach (var polygon in selection)
        {
            if (layer.CornersOf(polygon) is not { Count: >= 3 } corners || !shownFlags.TryGetValue(polygon, out var shown))
            {
                Notify(L("Certains polygones sont dans des tuiles qui ne sont plus chargées (trop loin) : approche la caméra."), warning: true);
                return;
            }
            region.Add(corners);
            flags.Add(shown with { Flags2 = shown.Flags2 & 0xFFFF0000u });
        }
        var lo = region.SelectMany(r => r).Aggregate(Vector3.Min);
        var hi = region.SelectMany(r => r).Aggregate(Vector3.Max);
        if (hi.X - lo.X > MaxRemadeSize || hi.Y - lo.Y > MaxRemadeSize)
        {
            Notify(L($"Zone trop grande (plus de {MaxRemadeSize:0} m) : choisis une zone plus petite."), warning: true);
            return;
        }
        var settings = new NavMeshGeneratorSettings();
        // Polygons of one tile with the same options may be joined.
        var kinds = selection.Select((p, i) => (p.Tile.ToLowerInvariant(), flags[i])).ToList();
        var distinct = kinds.Distinct().ToList();
        var groups = kinds.Select(k => distinct.IndexOf(k)).ToArray();
        var replaced = selection.ToHashSet();
        var around = layer.SidesIn(lo - new Vector3(1, 1, 10), hi + new Vector3(1, 1, 10))
            .Where(s => !replaced.Contains(new NavMeshPolygonRef(s.Side.Tile, s.Side.Polygon))).ToList();
        var read = game.CollisionReader();
        var min = lo - new Vector3(1, 1, settings.Below + 1);
        var max = hi + new Vector3(1, 1, settings.Above + settings.Headroom + 1);
        var cancel = new CancellationTokenSource();
        var work = Task.Run(() =>
        {
            var triangles = new List<Vector3>();
            foreach (var placed in read(min, max))
            {
                var mesh = placed.Mesh;
                var world = mesh.Vertices.Select(v => Vector3.Transform(v, placed.Transform)).ToArray();
                for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
                {
                    var a = world[mesh.Indices[i]];
                    var b = world[mesh.Indices[i + 1]];
                    var c = world[mesh.Indices[i + 2]];
                    if (MathF.Max(a.X, MathF.Max(b.X, c.X)) < min.X || MathF.Min(a.X, MathF.Min(b.X, c.X)) > max.X
                        || MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) < min.Y || MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) > max.Y)
                        continue;
                    triangles.Add(a);
                    triangles.Add(b);
                    triangles.Add(c);
                }
            }
            return NavMeshGenerator.Generate(triangles, region, settings, cancel.Token, groups);
        }, cancel.Token);
        _navGeneration = new NavGeneration(work, cancel, NavMeshEdits.Revision, selection, flags, around);
        Notify(L("Navmesh : calcul d'après les collisions..."));
    }

    public void CancelNavGeneration()
    {
        _navGeneration?.Cancel.Cancel();
        _navGeneration = null;
    }

    // Applies a finished generation (called every frame).
    public void FinishNavGeneration(NavMeshLayer layer)
    {
        if (_navGeneration is not { Work.IsCompleted: true } generation)
            return;
        _navGeneration = null;
        if (!generation.Work.IsCompletedSuccessfully)
        {
            if (generation.Work.Exception is { } error)
            {
                Diagnostics.ErrorLog.Add(L("Navmesh"), error.GetBaseException());
                Notify(L($"Navmesh : calcul impossible ({error.GetBaseException().Message})."), warning: true);
            }
            return;
        }
        if (NavMeshEdits.Revision != generation.Revision)
        {
            Notify(L("Navmesh : le navmesh a changé pendant le calcul, rien n'a été remplacé. Recommence."), warning: true);
            return;
        }
        var pieces = generation.Work.Result;
        var plan = NavStitching.Plan(pieces, generation.Around);
        if (plan.Kept.Count == 0)
        {
            Notify(L("Navmesh : aucun sol praticable relié au navmesh autour n'a été trouvé dans cette zone. Rien n'a été remplacé."), warning: true);
            return;
        }

        var deleted = new List<(NavMeshPolygonRef, bool, int)>();
        var removedAdded = new List<(NavMeshPolygonRef, NavMeshAddedPolygon?, int)>();
        var facts = new Dictionary<string, NavMeshLayer.TileFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var polygon in generation.Replaced)
        {
            if (NavMeshCatalog.KeyOf(polygon.Tile) is not { } key || layer.FactsOf(key) is not { } tile)
            {
                Notify(L("Certains polygones sont dans des tuiles qui ne sont plus chargées (trop loin) : approche la caméra."), warning: true);
                return;
            }
            facts[tile.Name] = tile;
            if (polygon.Polygon < tile.BasePolygons)
                deleted.Add((polygon, true, tile.BasePolygons));
            else
                removedAdded.Add((polygon, null, tile.BasePolygons));
        }

        // Numbers of the new polygons and vertices, tile by tile.
        var nextPolygon = facts.Values.ToDictionary(t => t.Name, t => NavMeshEdits.NextPolygon(t.Name, t.BasePolygons), StringComparer.OrdinalIgnoreCase);
        var nextVertex = facts.Values.ToDictionary(t => t.Name, t => NavMeshEdits.NextVertex(t.Name, t.BaseVertices), StringComparer.OrdinalIgnoreCase);
        var vertexAt = new Dictionary<(string, int, int, int), int>();
        var newVertices = new List<(NavMeshVertexRef, Vector3?)>();
        var refs = new Dictionary<int, NavMeshPolygonRef>();
        var added = new List<(NavMeshPolygonRef, NavMeshAddedPolygon?, int)>(removedAdded);
        foreach (int i in plan.Kept)
        {
            var piece = plan.Polygons[i];
            var source = generation.Replaced[pieces[i].Region];
            var tile = facts[source.Tile];
            var corners = new List<int>();
            foreach (var corner in piece)
            {
                var at = new Vector3(Math.Clamp(corner.X, tile.Min.X, tile.Max.X), Math.Clamp(corner.Y, tile.Min.Y, tile.Max.Y), corner.Z);
                var cell = (tile.Name, (int)MathF.Round(at.X * 100), (int)MathF.Round(at.Y * 100), (int)MathF.Round(at.Z * 100));
                if (!vertexAt.TryGetValue(cell, out int number))
                {
                    if (layer.VertexAt(tile.Name, at) is { } existing)
                        number = existing;
                    else
                    {
                        number = nextVertex[tile.Name]++;
                        newVertices.Add((new NavMeshVertexRef(tile.Name, number), at));
                    }
                    vertexAt[cell] = number;
                }
                if (corners.Count == 0 || corners[^1] != number)
                    corners.Add(number);
            }
            if (corners.Count > 1 && corners[0] == corners[^1])
                corners.RemoveAt(corners.Count - 1);
            if (corners.Count < 3)
                continue;
            var polygon = new NavMeshPolygonRef(tile.Name, nextPolygon[tile.Name]++);
            refs[i] = polygon;
            added.Add((polygon, new NavMeshAddedPolygon(corners, generation.Flags[pieces[i].Region]), tile.BasePolygons));
        }

        var links = new List<(NavMeshEdgeRef, NavMeshLinkTarget?)>();
        foreach (var (from, corner, to) in plan.Inside)
        {
            if (refs.TryGetValue(from, out var a) && refs.TryGetValue(to, out var b) && corner < added.First(x => x.Item1 == a).Item2!.Vertices.Count)
                links.Add((new NavMeshEdgeRef(a.Tile, a.Polygon, corner), new NavMeshLinkTarget(b.Tile, b.Polygon)));
        }
        foreach (var (from, corner, side) in plan.ToAround)
        {
            if (refs.TryGetValue(from, out var a) && corner < added.First(x => x.Item1 == a).Item2!.Vertices.Count)
                links.Add((new NavMeshEdgeRef(a.Tile, a.Polygon, corner), new NavMeshLinkTarget(side.Tile, side.Polygon)));
        }
        foreach (var (side, to) in plan.FromAround)
        {
            if (refs.TryGetValue(to, out var b))
                links.Add((side, new NavMeshLinkTarget(b.Tile, b.Polygon)));
        }

        var change = new NavMeshShapeEdit.Change { Deleted = deleted, Added = added, Vertices = newVertices, Links = links };
        Apply(new NavMeshShapeEdit(NavMeshEdits, L($"navmesh : refaire {generation.Replaced.Count} polygone(s) d'après les collisions"), change));
        SelectNavPolygons(refs.Values, CollisionSelectMode.Replace);
        Notify(L($"Navmesh : {generation.Replaced.Count} polygone(s) remplacé(s) par {refs.Count} fait(s) d'après les collisions, ")
            + L($"{plan.ToAround.Count} côté(s) reliés au navmesh autour. Ctrl+Z pour revenir en arrière."));
    }
}
