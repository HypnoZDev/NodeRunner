using NodeRunner.Data.NavMeshes;
using NodeRunner.Data.Native.Archives;
using NodeRunner.Data.Native.NavMeshes;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.App.World;

// Where the first version of each navmesh tile is read for a project: the project's own file kept in "originaux"
// once NodeRunner rewrote it, the project's own file never rewritten, else the game's. written: the tiles NodeRunner
// wrote into the stream folder at the last save.
internal sealed class NavMeshSource(string? stream, IReadOnlySet<string> written)
{
    public static readonly NavMeshSource Game = new(null, new HashSet<string>());

    public NavMeshFile? Read(NavMeshCatalog catalog, NavMeshTileKey key) =>
        ProjectFileOf(key.FileName) is { } file ? ReadDisk(file) : catalog.ReadFile(key);

    // The project's file the tile starts from, or null for the game's.
    public string? ProjectFileOf(string name)
    {
        if (stream is null)
            return null;
        string original = OriginalOf(stream, name);
        if (File.Exists(original))
            return original;
        string own = Path.Combine(stream, name);
        return File.Exists(own) && !written.Contains(name) ? own : null;
    }

    public static string OriginalOf(string stream, string name) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stream)) ?? stream, LooseFileOverlay.OriginalsFolderName, name);

    public static NavMeshFile ReadDisk(string file)
    {
        var info = new FileInfo(file);
        if (info.Length > ResourceFile.MaxInflatedSize)
            throw new InvalidDataException(L($"{info.Name} : fichier trop gros"));
        return YnvReader.ReadFile(ResourceFile.Read(File.ReadAllBytes(file)).Content);
    }
}
