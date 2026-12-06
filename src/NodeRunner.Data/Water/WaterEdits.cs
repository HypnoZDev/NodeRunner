using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.Water;

// The water changes of a project: items of the game's water files given new values. Saved next to the project
// (eau.json); the water files are written again from the game's with these changes.
public sealed class WaterEdits
{
    public const string FileName = "eau.json";

    private const int Format = 1;

    private readonly Dictionary<WaterRef, WaterArea> _changed = [];

    // Incremented on every change (the water shown and the savers compare it).
    public int Revision { get; private set; }

    public bool IsEmpty => _changed.Count == 0;

    public IReadOnlyDictionary<WaterRef, WaterArea> Changed => _changed;

    public int Count => _changed.Count;

    public bool TryGet(WaterRef item, out WaterArea area) => _changed.TryGetValue(item, out area);

    // area: the item's new values; null: back to the game's.
    public void Set(WaterRef item, WaterArea? area)
    {
        if (area is { } a)
            _changed[item] = a;
        else if (!_changed.Remove(item))
            return;
        Revision++;
    }

    // ---- eau.json ----

    private sealed record SavedArea(string File, string Kind, int Index, float MinX, float MaxX, float MinY, float MaxY, float Z,
        int Shape, bool Invisible, bool LimitedDepth, bool NoStencil, int[] Alpha, float Dampening, float Amplitude, float DirectionX,
        float DirectionY);

    private sealed record SavedEdits(int Format, List<SavedArea>? Changed);

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format,
        _changed.OrderBy(c => c.Key.File).ThenBy(c => c.Key.Kind).ThenBy(c => c.Key.Index).Select(c =>
        {
            var a = c.Value;
            return new SavedArea(Path.GetFileName(WaterMap.WaterFiles[c.Key.File]), c.Key.Kind.ToString(), c.Key.Index, a.MinX, a.MaxX, a.MinY,
                a.MaxY, a.Z, (int)a.Shape, a.Invisible, a.LimitedDepth, a.NoStencil, [a.Alpha1, a.Alpha2, a.Alpha3, a.Alpha4], a.Dampening,
                a.Amplitude, a.Direction.X, a.Direction.Y);
        }).ToList()), new JsonSerializerOptions { WriteIndented = true });

    public static WaterEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new WaterEdits();
        foreach (var s in saved.Changed ?? [])
        {
            int file = Array.FindIndex(WaterMap.WaterFiles, f => Path.GetFileName(f).Equals(s.File, StringComparison.OrdinalIgnoreCase));
            if (file < 0 || !Enum.TryParse<WaterKind>(s.Kind, out var kind) || s.Index < 0)
                throw new InvalidDataException($"{FileName} : élément inconnu ({s.File}, {s.Kind}, {s.Index}).");
            var alpha = s.Alpha is { Length: 4 } ? s.Alpha : [26, 26, 26, 26];
            edits._changed[new WaterRef(file, kind, s.Index)] = new WaterArea(kind, s.MinX, s.MaxX, s.MinY, s.MaxY)
            {
                Z = s.Z,
                Shape = (WaterQuadShape)s.Shape,
                Invisible = s.Invisible,
                LimitedDepth = s.LimitedDepth,
                NoStencil = s.NoStencil,
                Alpha1 = alpha[0],
                Alpha2 = alpha[1],
                Alpha3 = alpha[2],
                Alpha4 = alpha[3],
                Dampening = s.Dampening,
                Amplitude = s.Amplitude,
                Direction = new Vector2(s.DirectionX, s.DirectionY),
            };
        }
        return edits;
    }
}
