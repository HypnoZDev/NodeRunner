using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace NodeRunner.Data.Native.Rdr;

// The light of a Red Dead Redemption weather through the day ("tune\skyhat\kfskyhat_<weather>.xml"): curves of key
// frames, each an hour (0 to 24) and up to four values, named by the path of their element ("TODLight/KeyColor",
// "FillLights/SkyColor", "Fog/FarColorKF"...), and a few single values.
public sealed class RdrSkyhat
{
    private readonly Dictionary<string, (float Hour, Vector4 Value)[]> _curves = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Curves => _curves.Keys;

    // Single values that do not change with the hour ("Fog/fogStart", "Fog/fogEnd"...).
    private readonly Dictionary<string, float> _values = new(StringComparer.OrdinalIgnoreCase);

    public float? Value(string name) => _values.TryGetValue(name, out float value) ? value : null;

    public static RdrSkyhat Read(Stream xml)
    {
        var skyhat = new RdrSkyhat();
        var root = XDocument.Load(xml).Root ?? throw new InvalidDataException("kfskyhat : document vide");
        skyhat.Add(root, "");
        return skyhat;
    }

    private void Add(XElement element, string path)
    {
        foreach (var child in element.Elements())
        {
            string name = path.Length == 0 ? child.Name.LocalName : path + "/" + child.Name.LocalName;
            if (child.Element("KFData") is { } data)
            {
                if (Curve(data) is { Length: > 0 } keys)
                    _curves.TryAdd(name, keys);
            }
            else if (!child.HasElements && child.Attribute("value")?.Value is { } text)
            {
                if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                    _values.TryAdd(name, value);
            }
            else
            {
                Add(child, name);
            }
        }
    }

    // KFData: Channels (values per key), Keys, then KeyData: for each key its hour and its values.
    private static (float Hour, Vector4 Value)[]? Curve(XElement data)
    {
        if (!int.TryParse(data.Element("Channels")?.Attribute("value")?.Value, out int channels) || channels is < 1 or > 4)
            return null;
        var numbers = (data.Element("KeyData")?.Value ?? "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(text => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f)
            .ToArray();
        int stride = channels + 1;
        var keys = new (float, Vector4)[numbers.Length / stride];
        for (int k = 0; k < keys.Length; k++)
        {
            var value = Vector4.Zero;
            for (int c = 0; c < channels; c++)
                value[c] = numbers[k * stride + 1 + c];
            keys[k] = (numbers[k * stride], value);
        }
        return keys;
    }

    // The value at hour, between the two keys around it (the first and last keys hold before and after them).
    public Vector4? Sample(string curve, float hour)
    {
        if (!_curves.TryGetValue(curve, out var keys))
            return null;
        if (hour <= keys[0].Hour)
            return keys[0].Value;
        for (int k = 1; k < keys.Length; k++)
        {
            if (hour > keys[k].Hour)
                continue;
            var (h0, v0) = keys[k - 1];
            var (h1, v1) = keys[k];
            return h1 > h0 ? Vector4.Lerp(v0, v1, (hour - h0) / (h1 - h0)) : v1;
        }
        return keys[^1].Value;
    }
}
