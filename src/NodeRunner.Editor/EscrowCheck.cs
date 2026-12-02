using System.Text.RegularExpressions;

namespace NodeRunner.Editor;

// What FiveM Asset Escrow protects in a resource, before the upload to the Cfx portal or after it (files already
// encrypted). Only Lua scripts and .ydr / .ydd / .yft models are encrypted; everything else stays readable.
// Looks at file names, sizes and the first bytes only: nothing is ever decrypted.
public static class EscrowCheck
{
    public enum Kind
    {
        // Errors.
        NoAccessFile,
        TooLarge,

        // Warnings.
        NoLua54,
        ModelLeftOpen,
        ScriptLeftOpen,
        NuiPage,
        UnusedIgnore,
    }

    public static bool IsError(Kind kind) => kind < Kind.NoLua54;

    public sealed record Issue(Kind Kind, string File, long Value = 0);

    // Path: relative with '/'. Encrypted: the file is already escrowed. Ignored: named by escrow_ignore.
    // Protected: encrypted, or will be once uploaded.
    public sealed record Entry(string Path, long Bytes, bool Protectable, bool Encrypted, bool Ignored, bool Protected);

    public sealed record Result(bool Escrowed, List<Entry> Files, List<Issue> Issues)
    {
        public int Errors => Issues.Count(i => IsError(i.Kind));
        public int Warnings => Issues.Count - Errors;
    }

    // The portal refuses larger uploads.
    public const long MaxUploadBytes = 1L << 30;

    public const string AccessFileName = ".fxap";

    private static readonly byte[] EncryptedMagic = "FXAP"u8.ToArray();

    private static readonly string[] ModelExtensions = [".ydr", ".ydd", ".yft"];

    public static bool IsEncrypted(ReadOnlySpan<byte> head) => head.Length >= 4 && head[..4].SequenceEqual(EncryptedMagic);

    // files: relative path with '/', size, first bytes (4 are enough). lua: the manifest, null if none.
    public static Result Check(IReadOnlyList<(string Path, long Bytes, byte[] Head)> files, string? lua)
    {
        var manifest = lua is null ? null : ResourceExtras.Parse(lua);
        var ignore = manifest?.EscrowIgnore ?? [];
        bool Ignored(string path) => ignore.Any(p => ResourceExtras.Matches(p, path));

        var found = new List<(string Path, long Bytes, bool Protectable, bool Encrypted)>();
        foreach (var (path, bytes, head) in files)
        {
            string name = path[(path.LastIndexOf('/') + 1)..];
            if (name.Equals(AccessFileName, StringComparison.OrdinalIgnoreCase) || ResourceExtras.IsManifest(path))
                continue;
            string extension = Path.GetExtension(name).ToLowerInvariant();
            bool protectable = extension == ".lua" || ModelExtensions.Contains(extension);
            found.Add((path, bytes, protectable, IsEncrypted(head)));
        }

        // Once escrowed, what is not encrypted stays readable whatever the manifest says.
        bool escrowed = found.Any(e => e.Encrypted);
        var entries = found.Select(e =>
        {
            bool ignored = Ignored(e.Path);
            return new Entry(e.Path, e.Bytes, e.Protectable, e.Encrypted, ignored, escrowed ? e.Encrypted : e.Protectable && !ignored);
        }).ToList();
        var issues = new List<Issue>();
        if (escrowed && !files.Any(f => f.Path.Equals(AccessFileName, StringComparison.OrdinalIgnoreCase)))
            issues.Add(new Issue(Kind.NoAccessFile, AccessFileName));
        if (!escrowed)
        {
            long total = files.Sum(f => f.Bytes);
            if (total > MaxUploadBytes)
                issues.Add(new Issue(Kind.TooLarge, "", total));
        }
        bool scriptsToProtect = entries.Any(e => e.Protected && e.Path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase));
        // Asked for by the first escrow release; escrowed resources run without it today.
        if (!escrowed && scriptsToProtect && lua is not null && !Regex.IsMatch(lua, @"^\s*lua54\s*\(?\s*['""]yes['""]", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            issues.Add(new Issue(Kind.NoLua54, "fxmanifest.lua"));

        foreach (var e in entries.Where(e => e.Protectable && !e.Protected))
            issues.Add(new Issue(e.Path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ? Kind.ScriptLeftOpen : Kind.ModelLeftOpen, e.Path));
        if (lua is not null && Regex.IsMatch(lua, @"^\s*ui_page\b", RegexOptions.Multiline))
            issues.Add(new Issue(Kind.NuiPage, "fxmanifest.lua"));
        foreach (string pattern in ignore.Where(p => !entries.Any(e => ResourceExtras.Matches(p, e.Path))))
            issues.Add(new Issue(Kind.UnusedIgnore, pattern));
        return new Result(escrowed, entries, issues);
    }
}
