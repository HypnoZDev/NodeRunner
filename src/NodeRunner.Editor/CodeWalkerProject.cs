using System.Xml.Linq;

namespace NodeRunner.Editor;

// What becomes of a file listed by a CodeWalker project once imported.
public enum CodeWalkerFileState
{
    Editable,     // Copied and changed in NodeRunner (objects, collisions, types, roads).
    CopiedAsIs,   // Copied into the project and exported unchanged (models, textures, navmesh...).
    Missing,      // Not found where the project says.
    OutOfScope,   // Not taken (trains, audio): to be added to the resource by hand.
    SameName,     // Another listed file has the same name: FiveM streams by name, the first one is kept.
}

public sealed record CodeWalkerFile(string Family, string Listed, string FullPath, CodeWalkerFileState State)
{
    public string FileName => Path.GetFileName(FullPath);

    // For SameName: the file kept instead.
    public string? KeptInstead { get; init; }

    public bool IsTaken => State is CodeWalkerFileState.Editable or CodeWalkerFileState.CopiedAsIs;
}

// A .cwproj file (XML written by CodeWalker's project window): its name and its files by family, paths relative to
// the .cwproj folder (or absolute when on another drive).
public sealed record CodeWalkerProject(string Name, string ProjectFile, IReadOnlyList<CodeWalkerFile> Files)
{
    public const string Extension = ".cwproj";

    // Element of each family in the file, and the state of the files it lists.
    private static readonly (string Element, string Family, CodeWalkerFileState State)[] Families =
    [
        ("YmapFilenames", "YMAP", CodeWalkerFileState.Editable),
        ("YtypFilenames", "YTYP", CodeWalkerFileState.Editable),
        ("YbnFilenames", "YBN", CodeWalkerFileState.Editable),
        ("YndFilenames", "YND", CodeWalkerFileState.Editable),
        ("YnvFilenames", "YNV", CodeWalkerFileState.CopiedAsIs),
        ("YdrFilenames", "YDR", CodeWalkerFileState.CopiedAsIs),
        ("YddFilenames", "YDD", CodeWalkerFileState.CopiedAsIs),
        ("YftFilenames", "YFT", CodeWalkerFileState.CopiedAsIs),
        ("YtdFilenames", "YTD", CodeWalkerFileState.CopiedAsIs),
        ("ScenarioFilenames", "Scénarios", CodeWalkerFileState.CopiedAsIs),
        ("TrainsFilenames", "Trains", CodeWalkerFileState.OutOfScope),
        ("AudioRelFilenames", "Audio", CodeWalkerFileState.OutOfScope),
    ];

    public static bool IsProjectFile(string path) =>
        File.Exists(path) && string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<CodeWalkerFile> Taken => Files.Where(f => f.IsTaken);

    public static CodeWalkerProject Read(string path)
    {
        string full = Path.GetFullPath(path);
        XDocument document;
        try
        {
            document = XDocument.Load(full);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new InvalidDataException(L($"{Path.GetFileName(full)} n'est pas un projet CodeWalker lisible : {ex.Message}"), ex);
        }
        if (document.Root is not { Name.LocalName: "CodeWalkerProject" } root)
            throw new InvalidDataException(L($"{Path.GetFileName(full)} n'est pas un projet CodeWalker."));
        string folder = Path.GetDirectoryName(full)!;
        string name = root.Element("Name")?.Value.Trim() is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(full);

        var files = new List<CodeWalkerFile>();
        var kept = new Dictionary<string, CodeWalkerFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (element, family, state) in Families)
        {
            foreach (var item in root.Element(element)?.Elements("Item") ?? [])
            {
                string listed = item.Value.Trim();
                if (listed.Length == 0)
                    continue;
                string file = Resolve(folder, listed);
                var entry = new CodeWalkerFile(family, listed, file, state);
                if (!File.Exists(file))
                    entry = entry with { State = CodeWalkerFileState.Missing };
                else if (entry.IsTaken)
                {
                    if (kept.TryGetValue(entry.FileName, out var first))
                    {
                        if (string.Equals(first.FullPath, file, StringComparison.OrdinalIgnoreCase))
                            continue; // Listed twice: one is enough.
                        entry = entry with { State = CodeWalkerFileState.SameName, KeptInstead = first.FullPath };
                    }
                    else
                        kept[entry.FileName] = entry;
                }
                files.Add(entry);
            }
        }
        return new CodeWalkerProject(name, full, files);
    }

    private static string Resolve(string folder, string listed)
    {
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(listed) ? listed : Path.Combine(folder, listed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.Combine(folder, Path.GetFileName(listed));
        }
    }

    // The record kept in the project: where each file came from and what became of it.
    public string Report(Func<CodeWalkerFileState, string> stateText)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(L($"# Import du projet CodeWalker « {Name} »"));
        text.AppendLine();
        text.AppendLine(L($"Fichier : {ProjectFile}"));
        text.AppendLine();
        text.AppendLine(L("| Fichier | Famille | Devenu | Chemin d'origine |"));
        text.AppendLine("|---|---|---|---|");
        foreach (var file in Files)
            text.AppendLine($"| {file.FileName} | {file.Family} | {stateText(file.State)} | {file.FullPath} |");
        return text.ToString();
    }
}
