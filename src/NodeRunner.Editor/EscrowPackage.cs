using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace NodeRunner.Editor;

// A resource made ready for the Cfx portal: the models Asset Escrow can protect go to stream/locked, every other
// streamed file to stream/unlocked (named once by escrow_ignore), configuration scripts stay readable, and what only
// NodeRunner or Windows uses is left out. The resource folder itself is never changed: everything goes to a ZIP.
public static partial class EscrowPackage
{
    public const string LockedFolder = "stream/locked";
    public const string UnlockedFolder = "stream/unlocked";

    // Entries: resource path -> path in the ZIP (under the resource's name). Kept: escrow_ignore lines.
    // OpenScripts: scripts left readable (configuration). LeftOut: files not put in the ZIP.
    public sealed record Plan(List<(string Source, string Target)> Entries, string ManifestName, string Manifest, List<string> Kept,
        List<string> OpenScripts, List<string> LeftOut);

    private static readonly string[] ModelExtensions = [".ydr", ".ydd", ".yft"];

    private static readonly string[] LeftOutNames = [MapProject.FileName, "Thumbs.db", "desktop.ini", ".DS_Store"];

    // files: relative paths with '/'. lua: the manifest's text. name: the resource's folder name.
    public static Plan Prepare(string name, IReadOnlyList<string> files, string lua)
    {
        var entries = new List<(string, string)>();
        var leftOut = new List<string>();
        var openScripts = new List<string>();
        string manifestName = FiveMResource.ManifestFileName;
        foreach (string path in files)
        {
            if (LeftOut(path))
            {
                leftOut.Add(path);
                continue;
            }
            if (ResourceExtras.IsManifest(path))
            {
                manifestName = path;
                continue;
            }
            string target = path;
            string[] parts = path.Split('/');
            if (parts.Length > 1 && parts[0].Equals(FiveMResource.StreamFolderName, StringComparison.OrdinalIgnoreCase))
            {
                // Already sorted by hand: the part after locked / unlocked is kept as it is.
                string inner = string.Join('/', parts.Skip(parts.Length > 2 && parts[1] is "locked" or "unlocked" ? 2 : 1));
                bool model = ModelExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());
                target = $"{(model ? LockedFolder : UnlockedFolder)}/{inner}";
            }
            else if (IsConfiguration(path))
                openScripts.Add(path);
            entries.Add((path, $"{name}/{target}"));
        }

        var kept = new List<string>();
        if (entries.Any(e => e.Item2.StartsWith($"{name}/{UnlockedFolder}/", StringComparison.Ordinal)))
            kept.Add($"{UnlockedFolder}/**");
        kept.AddRange(openScripts);
        bool scripts = entries.Any(e => e.Item1.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) && !openScripts.Contains(e.Item1));
        // Files the manifest names (data_file, files) follow their move.
        foreach (var (source, target) in entries)
        {
            string moved = target[(name.Length + 1)..];
            if (moved != source)
                lua = Regex.Replace(lua, $@"(['""]){Regex.Escape(source)}\1", m => m.Groups[1].Value + moved + m.Groups[1].Value, RegexOptions.IgnoreCase);
        }
        return new Plan(entries, manifestName, Manifest(lua, kept, scripts), kept, openScripts, leftOut);
    }

    // The manifest with its own escrow_ignore replaced (its paths no longer match the new folders), and lua54 if needed.
    public static string Manifest(string lua, IReadOnlyList<string> kept, bool scripts)
    {
        string text = EscrowIgnore().Replace(lua, "").TrimEnd();
        var add = new StringBuilder();
        if (scripts && !Lua54().IsMatch(text))
            add.Append("\nlua54 'yes'\n");
        if (kept.Count > 0)
        {
            add.Append("\nescrow_ignore {\n");
            foreach (string path in kept)
                add.Append("    '").Append(path).Append("',\n");
            add.Append("}\n");
        }
        return text + "\n" + add;
    }

    // Writes the ZIP (replaced if it exists). folder: the resource on disk. written: files done so far.
    public static void Write(string folder, Plan plan, string zipPath, Action<int>? written = null, CancellationToken cancel = default)
    {
        string temporary = zipPath + ".tmp";
        File.Delete(temporary);
        using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
        {
            string root = plan.Entries.Count > 0 ? plan.Entries[0].Target.Split('/')[0] : Path.GetFileName(folder);
            using (var writer = new StreamWriter(zip.CreateEntry($"{root}/{plan.ManifestName}").Open(), new UTF8Encoding(false)))
                writer.Write(plan.Manifest);
            int done = 0;
            foreach (var (source, target) in plan.Entries)
            {
                cancel.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(Path.Combine(folder, source), target, CompressionLevel.Optimal);
                written?.Invoke(++done);
            }
        }
        File.Move(temporary, zipPath, overwrite: true);
    }

    // config.lua, shared/config.lua, config/*.lua: what buyers are expected to change.
    public static bool IsConfiguration(string path) =>
        path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)
        && path.Split('/').Any(p => Path.GetFileNameWithoutExtension(p).StartsWith("config", StringComparison.OrdinalIgnoreCase));

    private static bool LeftOut(string path)
    {
        string[] parts = path.Split('/');
        string file = parts[^1];
        return parts.Any(p => p.StartsWith(".noderunner", StringComparison.OrdinalIgnoreCase) || p.Equals(".git", StringComparison.OrdinalIgnoreCase))
            || LeftOutNames.Contains(file, StringComparer.OrdinalIgnoreCase)
            || file.Equals(EscrowCheck.AccessFileName, StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".nrbak", StringComparison.OrdinalIgnoreCase)
            || parts.Length == 1 && file.StartsWith("rapport-", StringComparison.OrdinalIgnoreCase) && file.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^[ \t]*escrow_ignore\s*\{[^}]*\}[ \t]*\r?\n?", RegexOptions.Multiline)]
    private static partial Regex EscrowIgnore();

    [GeneratedRegex(@"^\s*lua54\b", RegexOptions.Multiline)]
    private static partial Regex Lua54();
}
