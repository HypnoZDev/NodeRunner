using System.Globalization;
using System.Numerics;
using System.Xml;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Data.Water;

// Shape of a WaterQuad: the whole rectangle, or the half of it left when one corner is cut off along the diagonal
// (value of the "Type" field of water.xml).
public enum WaterQuadShape
{
    Rectangle = 0,

    WithoutNorthEast = 1,

    WithoutSouthEast = 2,

    WithoutSouthWest = 3,

    WithoutNorthWest = 4,
}

// A flat piece of water surface at height Z (sea at 0, lakes and rivers higher).
public readonly record struct WaterQuad(float MinX, float MaxX, float MinY, float MaxY, float Z, WaterQuadShape Shape)
{
    public IEnumerable<Vector3> Triangles()
    {
        var southWest = new Vector3(MinX, MinY, Z);
        var southEast = new Vector3(MaxX, MinY, Z);
        var northWest = new Vector3(MinX, MaxY, Z);
        var northEast = new Vector3(MaxX, MaxY, Z);
        Vector3[] corners = Shape switch
        {
            WaterQuadShape.WithoutNorthEast => [southWest, southEast, northWest],
            WaterQuadShape.WithoutSouthEast => [southWest, northEast, northWest],
            WaterQuadShape.WithoutSouthWest => [southEast, northEast, northWest],
            WaterQuadShape.WithoutNorthWest => [southWest, southEast, northEast],
            _ => [southWest, southEast, northWest, northWest, southEast, northEast],
        };
        return corners;
    }

    // Whether the surface covers a point (seen from above).
    public bool Contains(float x, float y)
    {
        if (x < MinX || x > MaxX || y < MinY || y > MaxY)
            return false;
        float u = MaxX > MinX ? (x - MinX) / (MaxX - MinX) : 0f;
        float v = MaxY > MinY ? (y - MinY) / (MaxY - MinY) : 0f;
        return Shape switch
        {
            WaterQuadShape.WithoutNorthEast => u + v <= 1f,
            WaterQuadShape.WithoutSouthEast => v >= u,
            WaterQuadShape.WithoutSouthWest => u + v >= 1f,
            WaterQuadShape.WithoutNorthWest => v <= u,
            _ => true,
        };
    }
}

// A zone of water.xml where the waves are smaller (harbours, marinas, behind breakwaters): their height is multiplied
// by Dampening (0 = flat).
public readonly record struct WaterCalming(float MinX, float MaxX, float MinY, float MaxY, float Dampening);

// A zone of water.xml where waves roll in towards the shore: their size (Amplitude, about metres) and the way they go.
public readonly record struct WaterWave(float MinX, float MaxX, float MinY, float MaxY, float Amplitude, Vector2 Direction);

// Colour of deep water at each place (the game's waterfog images): Rgba (4 bytes per texel, north row first) covers
// Area (min x, min y, max x, max y).
public sealed record WaterColorMap(int Width, int Height, byte[] Rgba, Vector4 Area);

// A tiling pattern of the game's water (Channels bytes per texel): height of the swell, light on the bottom...
public sealed record WaterPattern(int Width, int Height, int Channels, byte[] Values);

// Water surfaces of the map, read from the game's water.xml (and the Cayo Perico one): flat rectangles and triangles,
// and the zones where the waves are calmer or roll in towards the shore.
// A water file of the game as read: its bytes and its items by list (WaterKind).
public sealed record WaterSource(int File, byte[] Data, List<WaterArea>[] Areas);

public sealed class WaterMap
{
    public static readonly string[] WaterFiles =
    [
        @"common.rpf\data\levels\gta5\water.xml",
        @"update\update.rpf\common\data\levels\gta5\water_heistisland.xml",
    ];

    public List<WaterQuad> Quads { get; } = [];

    public List<WaterCalming> Calming { get; } = [];

    public List<WaterWave> Waves { get; } = [];

    // Rectangle covered by the main map's water file (min X, min Y, max X, max Y); the open ocean is outside.
    public Vector4 OceanBounds { get; set; }

    // Height of the open ocean (Vice City's sea is 6 m up).
    public float OceanHeight { get; set; }

    // Colour of the water per place: the main map first, then Cayo Perico's (empty: one colour everywhere).
    public List<WaterColorMap> ColorMaps { get; } = [];

    public WaterPattern? Caustics { get; set; }

    // Heights of the open sea's swell (grey), and how the waves rolling in change along their crest (grey).
    public WaterPattern? OceanWaves { get; set; }

    public WaterPattern? ShoreWaves { get; set; }

    // Small ripples: slope across and along (two channels, 0.5 = flat).
    public WaterPattern? Ripples { get; set; }

    public WaterPattern? Foam { get; set; }

    public List<string> Errors { get; } = [];

    // Height of the water surface at a point (the highest one when several cover it), the open ocean's outside the
    // map's water file; null where there is no water.
    public float? HeightAt(float x, float y)
    {
        float? best = null;
        foreach (var quad in Quads)
        {
            if (quad.Contains(x, y) && (best is null || quad.Z > best))
                best = quad.Z;
        }
        if (best is null && OceanBounds != Vector4.Zero
            && (x < OceanBounds.X || y < OceanBounds.Y || x > OceanBounds.Z || y > OceanBounds.W))
            return OceanHeight;
        return best;
    }

    // The game's water files as read (GTA V only; empty for the other games): every item with all its values.
    public List<WaterSource> Sources { get; } = [];

    // Incremented when the surfaces or zones change (Apply).
    public int Revision { get; private set; }

    public static WaterMap Load(IGameFileSystem files)
    {
        var map = new WaterMap();
        for (int i = 0; i < WaterFiles.Length; i++)
        {
            var path = WaterFiles[i];
            var data = files.ReadFile(path);
            if (data is null)
            {
                if (i == 0)
                    map.Errors.Add($"{path} : fichier introuvable");
                continue;
            }
            try
            {
                var areas = ReadAreas(new MemoryStream(data));
                map.Sources.Add(new WaterSource(i, data, areas));
                if (i == 0)
                    map.OceanBounds = BoundsOf(Visible(areas).ToList());
            }
            catch (XmlException ex)
            {
                map.Errors.Add($"{path} : {ex.Message}");
            }
        }
        map.Apply(null);
        return map;
    }

    // The surfaces and zones shown: those of the game's files with the project's changes.
    public void Apply(WaterEdits? edits)
    {
        Quads.Clear();
        Calming.Clear();
        Waves.Clear();
        foreach (var (_, area) in Areas(edits))
        {
            switch (area.Kind)
            {
                case WaterKind.Surface when !area.Invisible:
                    Quads.Add(area.ToQuad());
                    break;
                case WaterKind.Calm:
                    Calming.Add(area.ToCalming());
                    break;
                case WaterKind.Waves:
                    Waves.Add(area.ToWave());
                    break;
            }
        }
        Revision++;
    }

    // Every item of the game's files with the project's changes (deleted ones left out), then the project's added ones.
    public IEnumerable<(WaterRef Ref, WaterArea Area)> Areas(WaterEdits? edits)
    {
        foreach (var source in Sources)
        {
            for (int k = 0; k < source.Areas.Length; k++)
            {
                var list = source.Areas[k];
                for (int i = 0; i < list.Count; i++)
                {
                    var item = new WaterRef(source.File, (WaterKind)k, i);
                    if (edits is not null && edits.IsDeleted(item))
                        continue;
                    yield return (item, edits is not null && edits.TryGet(item, out var changed) ? changed : list[i]);
                }
            }
        }
        if (edits is null)
            yield break;
        foreach (var added in edits.Added)
            yield return added;
    }

    // An item of the game's files as the game has it; null if there is no such item.
    public WaterArea? Original(WaterRef item) =>
        Sources.FirstOrDefault(s => s.File == item.File) is { } source && (int)item.Kind < source.Areas.Length
            && item.Index >= 0 && item.Index < source.Areas[(int)item.Kind].Count
            ? source.Areas[(int)item.Kind][item.Index]
            : null;

    // An item with the project's changes; null if there is no such item (or it was deleted).
    public WaterArea? Current(WaterRef item, WaterEdits? edits)
    {
        if (edits is null)
            return Original(item);
        if (edits.IsDeleted(item))
            return null;
        if (edits.TryGet(item, out var changed))
            return changed;
        return WaterEdits.IsAdded(item) ? null : Original(item);
    }

    // One water file holding every item shown (the main map's and Cayo Perico's, with the project's changes), in the
    // game's layout: what a FiveM resource loads in place of the game's water.
    public string WriteXml(WaterEdits? edits)
    {
        var items = Areas(edits).Select(a => a.Area).ToList();
        var sb = new System.Text.StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding = \"UTF-8\"?>\n<WaterData>\n");
        foreach (var kind in new[] { WaterKind.Surface, WaterKind.Calm, WaterKind.Waves })
        {
            string section = SectionName(kind);
            sb.Append("  <").Append(section).Append(">\n");
            foreach (var a in items.Where(i => i.Kind == kind))
            {
                sb.Append("    <Item>\n");
                void Value(string name, string value) => sb.Append("      <").Append(name).Append(" value=\"").Append(value).Append("\" />\n");
                Value("minX", Number(a.MinX));
                Value("maxX", Number(a.MaxX));
                Value("minY", Number(a.MinY));
                Value("maxY", Number(a.MaxY));
                switch (kind)
                {
                    case WaterKind.Surface:
                        Value("Type", ((int)a.Shape).ToString(CultureInfo.InvariantCulture));
                        Value("IsInvisible", a.Invisible ? "true" : "false");
                        Value("HasLimitedDepth", a.LimitedDepth ? "true" : "false");
                        Value("z", Height(a.Z));
                        Value("a1", a.Alpha1.ToString(CultureInfo.InvariantCulture));
                        Value("a2", a.Alpha2.ToString(CultureInfo.InvariantCulture));
                        Value("a3", a.Alpha3.ToString(CultureInfo.InvariantCulture));
                        Value("a4", a.Alpha4.ToString(CultureInfo.InvariantCulture));
                        Value("NoStencil", a.NoStencil ? "true" : "false");
                        break;
                    case WaterKind.Calm:
                        Value("fDampening", Number(a.Dampening));
                        break;
                    default:
                        Value("Amplitude", Number(a.Amplitude));
                        Value("XDirection", Number(a.Direction.X));
                        Value("YDirection", Number(a.Direction.Y));
                        break;
                }
                sb.Append("    </Item>\n");
            }
            sb.Append("  </").Append(section).Append(">\n");
        }
        sb.Append("</WaterData>\n");
        return sb.ToString();

        static string Number(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        static string Height(float v) => v.ToString("0.0#####", CultureInfo.InvariantCulture);
    }

    private static IEnumerable<WaterQuad> Visible(List<WaterArea>[] areas) =>
        areas[(int)WaterKind.Surface].Where(a => !a.Invisible).Select(a => a.ToQuad());

    public static List<WaterQuad> Parse(Stream xml) => Read(xml).Quads;

    // The three lists of a water file: surfaces, calm zones, zones of waves rolling in.
    public static (List<WaterQuad> Quads, List<WaterCalming> Calming, List<WaterWave> Waves) Read(Stream xml)
    {
        var areas = ReadAreas(xml);
        return (Visible(areas).ToList(), areas[(int)WaterKind.Calm].Select(a => a.ToCalming()).ToList(),
            areas[(int)WaterKind.Waves].Select(a => a.ToWave()).ToList());
    }

    // Every item of a water file with all its values, by list (WaterKind), in the file's order.
    public static List<WaterArea>[] ReadAreas(Stream xml)
    {
        List<WaterArea>[] areas = [[], [], []];
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true });
        WaterKind? section = null;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            if (SectionOf(reader.Name) is { } kind)
            {
                section = kind;
                continue;
            }
            if (reader.Name != "Item" || section is null)
                continue;
            var values = new Dictionary<string, string>();
            using (var item = reader.ReadSubtree())
            {
                item.Read();
                while (item.Read())
                {
                    if (item.NodeType == XmlNodeType.Element && item.GetAttribute("value") is { } value)
                        values[item.Name] = value;
                }
            }

            float Get(string name) => values.TryGetValue(name, out var text)
                && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
            bool Flag(string name) => values.TryGetValue(name, out var text) && text.Equals("true", StringComparison.OrdinalIgnoreCase);
            int Alpha(string name) => values.ContainsKey(name) ? (int)Get(name) : 26;
            var area = new WaterArea(section.Value, Get("minX"), Get("maxX"), Get("minY"), Get("maxY"));
            areas[(int)section.Value].Add(section switch
            {
                WaterKind.Surface => area with
                {
                    Z = Get("z"),
                    Shape = (WaterQuadShape)(int)Get("Type"),
                    Invisible = Flag("IsInvisible"),
                    LimitedDepth = Flag("HasLimitedDepth"),
                    NoStencil = Flag("NoStencil"),
                    Alpha1 = Alpha("a1"),
                    Alpha2 = Alpha("a2"),
                    Alpha3 = Alpha("a3"),
                    Alpha4 = Alpha("a4"),
                },
                WaterKind.Calm => area with { Dampening = Get("fDampening") },
                _ => area with { Amplitude = Get("Amplitude"), Direction = new Vector2(Get("XDirection"), Get("YDirection")) },
            });
        }
        return areas;
    }

    public static string SectionName(WaterKind kind) => kind switch
    {
        WaterKind.Surface => "WaterQuads",
        WaterKind.Calm => "CalmingQuads",
        _ => "WaveQuads",
    };

    private static WaterKind? SectionOf(string name) => name switch
    {
        "WaterQuads" => WaterKind.Surface,
        "CalmingQuads" => WaterKind.Calm,
        "WaveQuads" => WaterKind.Waves,
        _ => null,
    };

    private static Vector4 BoundsOf(List<WaterQuad> quads) => quads.Count == 0
        ? Vector4.Zero
        : new Vector4(quads.Min(q => q.MinX), quads.Min(q => q.MinY), quads.Max(q => q.MaxX), quads.Max(q => q.MaxY));
}
