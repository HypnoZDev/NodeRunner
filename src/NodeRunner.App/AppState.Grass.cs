using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.App;

// Settings of the grass brush (grass tool).
internal sealed class GrassBrush
{
    public bool Erasing { get; set; }

    // Model of the tufts painted (0: none chosen yet).
    public uint Archetype { get; set; }

    public float Radius { get; set; } = 3f;

    // Tufts per square metre the brush fills up to.
    public float Density { get; set; } = 1f;

    // Colour of the ground the tufts take (0 to 1); null: the mean colour of that model's tufts nearby.
    public Vector3? Color { get; set; }

    // Size of the tufts, as shares of their model's size range.
    public float MinSize { get; set; }
    public float MaxSize { get; set; } = 1f;
}

internal sealed partial class AppState
{
    // Hand changes to the grass of the project (grass brush).
    public GrassEdits GrassEdits { get; private set; } = new();

    public GrassBrush GrassBrush { get; } = new();

    // Name of the project's own grass file (tufts painted where the game has no grass file).
    public string GrassFileName => $"{Project?.ResourceName ?? FiveMResource.DefaultName}_grass.ymap";

    public bool GrassPending => GrassEdits.Revision != _savedGrassRevision;

    private int _savedGrassRevision;

    private void LoadGrassEdits()
    {
        GrassEdits = new GrassEdits();
        if (Project is { } project && Path.Combine(project.Folder, GrassEdits.FileName) is var file && File.Exists(file))
        {
            try
            {
                GrassEdits = GrassEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or FormatException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{GrassEdits.FileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedGrassRevision = GrassEdits.Revision;
        _stroke = null;
    }

    private void SaveGrassEdits(string stream, MapFileSaver.Report report)
    {
        // The grass files and herbe.json change together or not at all.
        var batch = new FileBatch();
        if (PlanGrassEdits(stream, report, batch) is not { } names)
            return;
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{GrassEdits.FileName} : {ex.Message}");
            return;
        }
        report.Saved.AddRange(names);
    }

    // What SaveGrassEdits writes, added to batch: the grass file names; null when one could not be built (reported).
    private List<string>? PlanGrassEdits(string stream, MapFileSaver.Report report, FileBatch batch)
    {
        if (Project is not { } project)
            return null;
        string file = Path.Combine(project.Folder, GrassEdits.FileName);
        try
        {
            if (File.Exists(file))
                GrassFileSaver.PlanRemovals(GrassEdits.FromJson(File.ReadAllText(file)).Files, GrassEdits, GrassFileName, stream, batch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or FormatException)
        {
            report.Errors.Add($"{GrassEdits.FileName} : {ex.Message}");
            return null;
        }
        int errors = report.Errors.Count;
        var names = GrassFileSaver.Plan(World, GrassEdits, GrassFileName, stream, report, batch);
        if (report.Errors.Count > errors)
            return null;
        if (GrassEdits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, GrassEdits.ToJson());
        return names;
    }

    // ---- Brush strokes ----

    private sealed class StrokeFile
    {
        public readonly List<GrassTuft> Added = [];
        public readonly List<GrassTuft> Erased = [];
        public readonly List<long> ErasedOriginals = [];
    }

    private Dictionary<string, StrokeFile>? _stroke;
    private readonly List<GrassKind> _strokeKinds = [];

    public bool IsPaintingGrass => _stroke is not null;

    public void BeginGrassStroke()
    {
        _stroke = new Dictionary<string, StrokeFile>(StringComparer.Ordinal);
        _strokeKinds.Clear();
    }

    // One dab of the brush at a point of the ground (normal: its slope there): fills the disc up to the density with
    // tufts of the chosen model, or takes the tufts in it away. Shown at once; one undo step per stroke (EndGrassStroke).
    public void GrassDab(GrassLayer layer, Vector3 center, Vector3 normal)
    {
        if (_stroke is null || !Features.Editing)
            return;
        var brush = GrassBrush;
        float radius = Math.Clamp(brush.Radius, 0.25f, 25f);
        if (brush.Erasing)
        {
            EraseGrass(layer, center, radius);
            return;
        }
        var grassKind = GrassEdits.Kinds.GetValueOrDefault(brush.Archetype)
            ?? (layer.Kinds.TryGetValue(brush.Archetype, out var seen) ? seen.Kind : null);
        if (grassKind is null)
            return;
        if (!GrassEdits.Kinds.ContainsKey(grassKind.Archetype))
        {
            GrassEdits.SetKind(grassKind);
            _strokeKinds.Add(grassKind);
        }

        // Up to the density: the tufts already in the disc count.
        float area = MathF.PI * radius * radius;
        int present = layer.OriginalTuftsNear(center, radius, GrassEdits).Count() + AddedNear(layer, center, radius).Count();
        int wanted = (int)MathF.Round(Math.Clamp(brush.Density, 0.05f, 20f) * area) - present;
        if (wanted <= 0)
            return;
        wanted = Math.Min(wanted, 4000);

        var collisions = World.Collisions is null ? null
            : CollisionQuery.CollisionIn(World, center - new Vector3(radius, radius, 1000f), center + new Vector3(radius, radius, GroundSnap.MaxRise + 1f), CollisionEdits);
        var n = Vector3.Normalize(normal.Z < 0.2f ? Vector3.UnitZ : normal);
        var color = brush.Color ?? layer.Kinds.GetValueOrDefault(brush.Archetype).Color;
        if (color == Vector3.Zero)
            color = new Vector3(0.35f, 0.45f, 0.2f);
        var random = Random.Shared;
        string file = layer.FilesAt(center).FirstOrDefault() ?? GrassEdits.ProjectFile;
        var tufts = new List<GrassTuft>(wanted);
        for (int i = 0; i < wanted; i++)
        {
            float angle = random.NextSingle() * MathF.Tau, distance = radius * MathF.Sqrt(random.NextSingle());
            var offset = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * distance;
            // On the plane of the ground at the centre, then down onto the collision when there is one.
            float z = center.Z - (n.X * offset.X + n.Y * offset.Y) / n.Z;
            if (collisions is not null && GroundSnap.HighestBelow(collisions, new Vector2(center.X + offset.X, center.Y + offset.Y), z + GroundSnap.MaxRise) is { } ground)
                z = ground;
            static byte Byte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
            float shade = 1f + (random.NextSingle() - 0.5f) * 0.12f;
            float size = brush.MinSize + (brush.MaxSize - brush.MinSize) * random.NextSingle();
            tufts.Add(new GrassTuft(GrassEdits.NewId(), brush.Archetype, new Vector3(center.X + offset.X, center.Y + offset.Y, z),
                Byte(n.X * 0.5f + 0.5f), Byte(n.Y * 0.5f + 0.5f), Byte(color.X * shade), Byte(color.Y * shade), Byte(color.Z * shade), Byte(size)));
        }
        GrassEdits.Add(file, tufts);
        Stroke(file).Added.AddRange(tufts);
        _strokeAddedIds.UnionWith(tufts.Select(t => t.Id));
    }

    private void EraseGrass(GrassLayer layer, Vector3 center, float radius)
    {
        foreach (var group in layer.OriginalTuftsNear(center, radius, GrassEdits).GroupBy(t => t.File).ToList())
        {
            var references = group.Select(t => t.Reference).ToList();
            GrassEdits.RemoveOriginals(group.Key, references);
            Stroke(group.Key).ErasedOriginals.AddRange(references);
        }
        foreach (var group in AddedNear(layer, center, radius).GroupBy(t => t.File).ToList())
        {
            var tufts = group.Select(t => t.Tuft).ToList();
            GrassEdits.RemoveAdded(group.Key, tufts.Select(t => t.Id));
            // A tuft painted during this stroke simply goes; one painted before is kept, to be put back by Undo.
            var stroke = Stroke(group.Key);
            var fresh = tufts.Where(t => _strokeAddedIds.Contains(t.Id)).Select(t => t.Id).ToHashSet();
            stroke.Added.RemoveAll(t => fresh.Contains(t.Id));
            stroke.Erased.AddRange(tufts.Where(t => !fresh.Contains(t.Id)));
        }
    }

    private readonly HashSet<long> _strokeAddedIds = [];

    private IEnumerable<(string File, GrassTuft Tuft)> AddedNear(GrassLayer layer, Vector3 center, float radius)
    {
        float r2 = radius * radius;
        foreach (string file in layer.FilesNear(center, radius).Append(GrassEdits.ProjectFile).Distinct())
        {
            foreach (var tuft in GrassEdits.AddedIn(file))
            {
                var p = tuft.Position;
                if (Vector2.DistanceSquared(new Vector2(p.X, p.Y), new Vector2(center.X, center.Y)) <= r2 && MathF.Abs(p.Z - center.Z) <= radius + 2f)
                    yield return (file, tuft);
            }
        }
    }

    private StrokeFile Stroke(string file)
    {
        if (!_stroke!.TryGetValue(file, out var stroke))
            _stroke[file] = stroke = new StrokeFile();
        return stroke;
    }

    // The stroke becomes one undo step (already applied).
    public void EndGrassStroke()
    {
        if (_stroke is not { } stroke)
            return;
        _stroke = null;
        _strokeAddedIds.Clear();
        var changes = stroke.Where(s => s.Value.Added.Count + s.Value.Erased.Count + s.Value.ErasedOriginals.Count > 0)
            .Select(s => new GrassFileChange(s.Key, s.Value.Added.ToList(), s.Value.Erased.ToList(), s.Value.ErasedOriginals.ToList())).ToList();
        if (changes.Count == 0)
            return;
        int added = changes.Sum(c => c.Added.Count), erased = changes.Sum(c => c.Erased.Count + c.ErasedOriginals.Count);
        string description = added > 0 && erased == 0 ? L($"herbe : {added} touffe(s) ajoutée(s)")
            : added == 0 ? L($"herbe : {erased} touffe(s) effacée(s)")
            : L($"herbe : {added} touffe(s) ajoutée(s), {erased} effacée(s)");
        History.Add(new GrassPaintEdit(GrassEdits, description, _strokeKinds.ToList(), changes));
    }
}
