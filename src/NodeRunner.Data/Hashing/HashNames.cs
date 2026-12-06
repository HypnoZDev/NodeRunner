using System.Runtime.InteropServices;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Data.Hashing;

// Finds the readable name behind a hash.
public sealed class HashNames
{
    private static readonly string[] NamedExtensions = [".ydr", ".yft", ".ydd", ".ytd", ".ymap", ".ytyp", ".ybn"];
    private static readonly string[] GroupDictionarySuffixes = ["_slod_children", "_dslod_children"];
    private const int MaxGroupNumber = 99;

    private readonly Dictionary<uint, string> _names = new();

    // Names may be learnt while the interface runs (a name typed in the search): reads and writes are locked.
    private readonly Lock _lock = new();

    public int Count
    {
        get { lock (_lock) return _names.Count; }
    }

    public void Add(string name)
    {
        lock (_lock)
            _names.TryAdd(Joaat.Hash(name), name.ToLowerInvariant());
    }

    // Adds the names of a text file written by the user (one name per line; empty lines and lines starting with // or
    // # are skipped).
    public int AddLines(IEnumerable<string> lines)
    {
        int count = 0;
        foreach (var line in lines)
        {
            string name = line.Trim();
            if (name.Length == 0 || name.StartsWith("//") || name.StartsWith('#'))
                continue;
            Add(name);
            count++;
        }
        return count;
    }

    public string? TryGet(uint hash)
    {
        lock (_lock)
            return _names.GetValueOrDefault(hash);
    }

    public string Describe(uint hash) => TryGet(hash) ?? $"0x{hash:X8}";

    // Names of every model, texture dictionary, map and collision file of the game, plus the names of simplified
    // models, which are stored in dictionaries (.ydd) keeping only hashes.
    public static HashNames FromFileNames(GameContent content, IReadOnlySet<uint> wanted)
    {
        // One extension per thread; the names are added in the same order as one after the other, so that the same
        // name wins when two share a hash.
        var found = new List<(uint Hash, string Name, string? Ending)>[NamedExtensions.Length];
        Parallel.For(0, NamedExtensions.Length, i =>
            found[i] = NamesOf(content.EnumerateFiles(NamedExtensions[i], withInactiveFallback: true), wanted));

        var names = new HashNames();
        foreach (var list in found)
        {
            foreach (var (hash, name, ending) in list)
            {
                ref string? value = ref CollectionsMarshal.GetValueRefOrAddDefault(names._names, hash, out bool exists);
                if (!exists)
                    value = (ending is null ? name : name + ending).ToLowerInvariant();
            }
        }
        return names;
    }

    private static readonly string[] LodEndings = ["_lod", "_loda", "_lodb"];

    private static List<(uint Hash, string Name, string? Ending)> NamesOf(List<string> paths, IReadOnlySet<uint> wanted)
    {
        var found = new List<(uint, string, string?)>(paths.Count + paths.Count / 4);
        foreach (var path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            uint start = Joaat.Mix(0, name);
            found.Add((Joaat.Finish(start), name, null));
            foreach (var ending in LodEndings)
            {
                uint hash = Joaat.Finish(Joaat.Mix(start, ending));
                if (wanted.Contains(hash))
                    found.Add((hash, name, ending));
            }

            foreach (var suffix in GroupDictionarySuffixes)
            {
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string group = name[..^suffix.Length];
                for (int i = 0; i <= MaxGroupNumber; i++)
                {
                    string member = $"{group}_{i:00}_lod";
                    uint hash = Joaat.Hash(member);
                    if (wanted.Contains(hash))
                        found.Add((hash, member, null));
                }
            }
        }
        return found;
    }
}
