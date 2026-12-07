using System.Numerics;
using System.Text.Json;

namespace NodeRunner.Data.Water;

// How the project has an item of the water files. Area: its new values (an added item: its values; null: the game's,
// or no such item when added). Deleted: a game item taken out.
public readonly record struct WaterState(WaterArea? Area, bool Deleted)
{
    public static readonly WaterState Unchanged = new(null, false);
}

// The water changes of a project: items of the game's water files given new values or deleted, and items added.
// Saved next to the project (eau.json); the export writes one water file from the game's with these changes.
public sealed class WaterEdits
{
    // Added items are numbered from here (random numbers, so that two people adding in an Online session never meet).
    public const int AddedBase = 1 << 24;

    public static bool IsAdded(WaterRef item) => item.Index >= AddedBase;

    public static WaterRef NewRef(WaterKind kind) => new(0, kind, AddedBase + Random.Shared.Next(int.MaxValue - AddedBase));

    public const string FileName = "eau.json";

    private const int Format = 1;

    private readonly Dictionary<WaterRef, WaterArea> _changed = [];

    private readonly HashSet<WaterRef> _deleted = [];

    // Incremented on every change (the water shown and the savers compare it).
    public int Revision { get; private set; }

    public bool IsEmpty => _changed.Count == 0 && _deleted.Count == 0;

    // Changed and added items.
    public IReadOnlyDictionary<WaterRef, WaterArea> Changed => _changed;

    public IReadOnlyCollection<WaterRef> Deleted => _deleted;

    public int Count => _changed.Count + _deleted.Count;

    public bool TryGet(WaterRef item, out WaterArea area) => _changed.TryGetValue(item, out area);

    public bool IsDeleted(WaterRef item) => _deleted.Contains(item);

    // Added items, in a fixed order (the order they are written in).
    public IEnumerable<(WaterRef Ref, WaterArea Area)> Added =>
        _changed.Where(c => IsAdded(c.Key)).OrderBy(c => c.Key.Kind).ThenBy(c => c.Key.Index).Select(c => (c.Key, c.Value));

    public WaterState StateOf(WaterRef item) =>
        new(_changed.TryGetValue(item, out var area) ? area : null, _deleted.Contains(item));

    // area: the item's new values; null: back to the game's (an added item: removed).
    public void Set(WaterRef item, WaterArea? area) => Set(item, new WaterState(area, false));

    public void Set(WaterRef item, WaterState state)
    {
        if (StateOf(item) == state)
            return;
        if (state.Area is { } a)
            _changed[item] = a;
        else
            _changed.Remove(item);
        if (state.Deleted && !IsAdded(item))
            _deleted.Add(item);
        else
            _deleted.Remove(item);
        Revision++;
    }

    // ---- eau.json ----

    private sealed record SavedArea(string File, string Kind, int Index, float MinX, float MaxX, float MinY, float MaxY, float Z,
        int Shape, bool Invisible, bool LimitedDepth, bool NoStencil, int[] Alpha, float Dampening, float Amplitude, float DirectionX,
        float DirectionY);

    private sealed record SavedRef(string File, string Kind, int Index);

    private sealed record SavedEdits(int Format, List<SavedArea>? Changed, List<SavedRef>? Deleted = null);

    private static string FileNameOf(int file) => Path.GetFileName(WaterMap.WaterFiles[file]);

    private static WaterRef RefOf(string fileName, string kindName, int index)
    {
        int file = Array.FindIndex(WaterMap.WaterFiles, f => Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (file < 0 || !Enum.TryParse<WaterKind>(kindName, out var kind) || index < 0)
            throw new InvalidDataException($"{FileName} : élément inconnu ({fileName}, {kindName}, {index}).");
        return new WaterRef(file, kind, index);
    }

    public string ToJson() => JsonSerializer.Serialize(new SavedEdits(Format,
        _changed.OrderBy(c => c.Key.File).ThenBy(c => c.Key.Kind).ThenBy(c => c.Key.Index).Select(c =>
        {
            var a = c.Value;
            return new SavedArea(FileNameOf(c.Key.File), c.Key.Kind.ToString(), c.Key.Index, a.MinX, a.MaxX, a.MinY,
                a.MaxY, a.Z, (int)a.Shape, a.Invisible, a.LimitedDepth, a.NoStencil, [a.Alpha1, a.Alpha2, a.Alpha3, a.Alpha4], a.Dampening,
                a.Amplitude, a.Direction.X, a.Direction.Y);
        }).ToList(), _deleted.Count == 0 ? null
            : _deleted.OrderBy(d => d.File).ThenBy(d => d.Kind).ThenBy(d => d.Index)
                .Select(d => new SavedRef(FileNameOf(d.File), d.Kind.ToString(), d.Index)).ToList()),
        new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    public static WaterEdits FromJson(string json)
    {
        var saved = JsonSerializer.Deserialize<SavedEdits>(json) ?? throw new InvalidDataException($"{FileName} vide.");
        if (saved.Format > Format)
            throw new InvalidDataException($"{FileName} : fait par une version plus récente de NodeRunner.");
        var edits = new WaterEdits();
        foreach (var s in saved.Changed ?? [])
        {
            var item = RefOf(s.File, s.Kind, s.Index);
            var alpha = s.Alpha is { Length: 4 } ? s.Alpha : [26, 26, 26, 26];
            edits._changed[item] = new WaterArea(item.Kind, s.MinX, s.MaxX, s.MinY, s.MaxY)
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
        foreach (var d in saved.Deleted ?? [])
        {
            var item = RefOf(d.File, d.Kind, d.Index);
            if (!IsAdded(item))
                edits._deleted.Add(item);
        }
        return edits;
    }
}
