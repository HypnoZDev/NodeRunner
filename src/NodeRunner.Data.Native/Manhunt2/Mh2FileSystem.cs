using NodeRunner.Data.FileSystem;

namespace NodeRunner.Data.Native.Manhunt2;

// The files of a Manhunt 2 installation: loose files (no archive), one folder per level and the "global" folder shared
// by all of them. Paths are relative to the game folder ("levels\A01_Escape_Asylum\scene1_pc.bsp").
public sealed class Mh2FileSystem
{
    // Folders NodeRunner reads; the sounds and films are left out.
    private static readonly string[] GameFolders = ["levels", "global"];

    private readonly SortedDictionary<string, long> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _levels = [];

    public string? Folder { get; private set; }

    public IReadOnlyCollection<string> AllFiles => _files.Keys;

    // Level folder names ("A01_Escape_Asylum"), in the order of the game.
    public IReadOnlyList<string> Levels => _levels;

    public void Open(string folder)
    {
        _files.Clear();
        _levels.Clear();
        string root = Path.GetFullPath(folder);
        foreach (string sub in GameFolders)
        {
            string dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir))
                continue;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                _files[Path.GetRelativePath(root, file.FullName)] = file.Length;
        }
        string levels = Path.Combine(root, "levels");
        if (Directory.Exists(levels))
            _levels.AddRange(Directory.EnumerateDirectories(levels)
                .Where(d => File.Exists(Path.Combine(d, "scene1_pc.bsp")))
                .Select(Path.GetFileName).OfType<string>()
                .Order(StringComparer.OrdinalIgnoreCase));
        Folder = root;
    }

    public bool FileExists(string path) => _files.ContainsKey(path);

    // Size on disk, and once decompressed (read from the header).
    public (long Stored, long Size)? GetSize(string path)
    {
        if (Folder is null || !_files.TryGetValue(path, out long stored))
            return null;
        try
        {
            using var input = File.OpenRead(Path.Combine(Folder, path));
            Span<byte> header = stackalloc byte[Z2hm.HeaderSize];
            int read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            return (stored, Z2hm.SizeOf(header[..read]) ?? stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The file as the game reads it (decompressed); null when it is not part of the game.
    public byte[]? ReadFile(string path) =>
        ReadStoredFile(path) is { } stored ? Z2hm.Decompress(stored, path) : null;

    // The file as it sits on disk.
    public byte[]? ReadStoredFile(string path)
    {
        if (Folder is null || !_files.ContainsKey(path))
            return null;
        return ReadLimits.ReadFile(Path.Combine(Folder, path), ReadLimits.ArchivedFile, path);
    }

    public string LevelFile(string level, string name) => Path.Combine("levels", level, name);
}
