using System.IO.Compression;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Editor;

// Ignored: package commands that give no streamed file (whole .rpf archives, xml edits...). Author: from an OpenIV package.
public sealed record ImportResult(MapProject Project, int Copied, IReadOnlyList<string> Skipped, IReadOnlyList<string> Ignored, string? Author)
{
    // Copied files locked by FiveM's Asset Escrow (see ProtectedFile).
    public IReadOnlyList<string> Protected { get; init; } = [];

    // XML exports (Sollumz, CodeWalker) converted to game files, among Copied.
    public int Converted { get; init; }

    // Files of the project replaced by a file of the same name, among Copied (AddToProject).
    public int Replaced { get; init; }

    // Data files of the imported resource kept in the project's resource folder (sounds, timecycle, .meta...).
    public int ResourceFiles { get; init; }
}

// What one import may read (ReadLimits): per streamed file, per XML export, per data file or image of the resource, and
// in all, counted once decompressed.
public sealed record ImportLimits(long MapFile, long XmlExport, long ResourceFile, long Total)
{
    public static readonly ImportLimits Default =
        new(ReadLimits.MapFile, ReadLimits.XmlExport, ReadLimits.ResourceFile, ReadLimits.Import);
}

// Imports a mapping made elsewhere as a new project: a FiveM resource or a plain "stream" folder, a .zip of one, or an
// OpenIV package (.oiv, or its unzipped folder). Its streamed files are copied into the project's stream folder, where
// a file with a game name replaces the game's file (like in FiveM); the original is never changed.
public static class MappingImport
{
    public static readonly string[] StreamedExtensions =
        [".ymap", ".ytyp", ".ybn", ".ydr", ".ydd", ".yft", ".ytd", ".ynd", ".ynv", ".ymf", ".ycd", ".ymt"];

    public static readonly string[] ArchiveExtensions = [".oiv", ".zip"];

    public static bool IsStreamed(string name) => StreamedExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    // A streamed file exported as XML by Sollumz or CodeWalker ("name.ybn.xml").
    public static bool IsXmlExport(string name) =>
        name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && IsStreamed(name[..^4]);

    public static bool IsImported(string name) => IsStreamed(name) || IsXmlExport(name);

    // Game file name of an imported file ("name.ybn.xml" -> "name.ybn").
    private static string TargetName(string name) => IsXmlExport(name) ? name[..^4] : name;

    public static bool IsArchive(string path) => ArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // What can be dropped on the window or picked: a folder, a .oiv, a .zip, or a map file or its XML export.
    public static bool CanImport(string path) =>
        Directory.Exists(path) || File.Exists(path) && (IsArchive(path) || IsImported(Path.GetFileName(path)));

    // Streamed files anywhere under the folder (resources often nest them: stream/maps/..., several resources...).
    // One file per name: FiveM streams by name, the first one found wins.
    public static (List<string> Files, List<string> Duplicates) FindFiles(string folder, bool withXmlExports = false)
    {
        var files = new List<string>();
        var duplicates = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!(IsStreamed(file) || withXmlExports && IsXmlExport(file)))
                continue;
            if (names.Add(TargetName(Path.GetFileName(file))))
                files.Add(file);
            else
                duplicates.Add(Path.GetRelativePath(folder, file));
        }
        return (files, duplicates);
    }

    // What to add again from a watched folder after its files changed: the changed files that can be imported; for
    // another file (an image of a .ytd.xml...), the XML exports of its folder and of the folder above, inside the
    // watched one. The watched folder itself among the changes (events lost) = all of it.
    public static List<string> WatchedSources(IEnumerable<string> changed, string folder)
    {
        folder = Path.GetFullPath(folder).TrimEnd('\\', '/');
        var sources = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string file)
        {
            if (seen.Add(file))
                sources.Add(file);
        }
        bool Inside(string path) => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        foreach (string path in changed.Select(p => Path.GetFullPath(p).TrimEnd('\\', '/')))
        {
            if (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase))
                return Directory.Exists(folder) ? [folder] : [];
            if (!Inside(path) || !File.Exists(path))
                continue;
            if (IsImported(Path.GetFileName(path)))
            {
                Add(path);
                continue;
            }
            string? directory = Path.GetDirectoryName(path);
            for (int level = 0; level < 2 && directory is not null && (Inside(directory) || string.Equals(directory, folder, StringComparison.OrdinalIgnoreCase)); level++)
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*.xml").Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (IsXmlExport(Path.GetFileName(file)))
                        Add(file);
                }
                if (string.Equals(directory, folder, StringComparison.OrdinalIgnoreCase))
                    break;
                directory = Path.GetDirectoryName(directory);
            }
        }
        return sources;
    }

    // A free folder for the project in projectsFolder ("name", then "name 2"...).
    public static string FreeFolder(string projectsFolder, string name)
    {
        string baseName = MapProject.ToFolderName(name);
        string folder = Path.Combine(projectsFolder, baseName);
        for (int i = 2; Directory.Exists(folder) || File.Exists(folder); i++)
            folder = Path.Combine(projectsFolder, $"{baseName} {i}");
        return folder;
    }

    private sealed class Plan(ImportLimits limits, CancellationToken cancel) : IDisposable
    {
        public readonly ImportLimits Limits = limits;
        public readonly ReadBudget Budget = new(limits.Total);
        public readonly CancellationToken Cancel = cancel;
        public string? Name;
        public string? Author;
        public readonly List<(string Name, string Source, Func<Stream> Open, Func<string, byte[]?> ReadSibling)> Files = [];
        public readonly List<string> Duplicates = [];
        public readonly List<string> Ignored = [];
        public readonly List<IDisposable> Archives = [];
        // Data files of an imported resource (ResourceExtras), relative to its folder, and their manifest lines.
        public readonly List<(string Relative, Func<Stream> Open)> Extras = [];
        public readonly List<string> ExtraLines = [];
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

        // readSibling: reads a file by path relative to this one's folder (the images of a .ytd.xml...).
        public void Add(string name, string shown, Func<Stream> open, Func<string, byte[]?>? readSibling = null)
        {
            if (_names.Add(TargetName(name)))
                Files.Add((TargetName(name), name, open, readSibling ?? (_ => null)));
            else
                Duplicates.Add(shown);
        }

        // A small file read whole (manifest, package description, image of an XML export), within the limits.
        public byte[] ReadSmall(Stream input, string what)
        {
            using (input)
                return ReadLimits.ReadAll(input, Limits.ResourceFile, what, 0, Budget, Cancel);
        }

        public string ReadText(Stream input, string what)
        {
            using var reader = new StreamReader(new MemoryStream(ReadSmall(input, what)));
            return reader.ReadToEnd();
        }

        public void Dispose()
        {
            foreach (var archive in Archives)
                archive.Dispose();
        }
    }

    // xmlConverters: by game extension (".ybn"), turns an XML export into the game file; XML exports of other types
    // are left out.
    public static ImportResult Import(string source, string projectsFolder, MapVersion mapVersion, string? lastDlcPack,
        IReadOnlyDictionary<string, Func<XmlExport, byte[]>>? xmlConverters = null, ImportLimits? limits = null,
        CancellationToken cancel = default) =>
        Import([source], projectsFolder, mapVersion, lastDlcPack, xmlConverters, limits, cancel);

    // sources: folders, archives and single files, imported together in a new project; projectName: given by the
    // caller (a CodeWalker project), otherwise taken from the sources.
    public static ImportResult Import(IReadOnlyList<string> sources, string projectsFolder, MapVersion mapVersion, string? lastDlcPack,
        IReadOnlyDictionary<string, Func<XmlExport, byte[]>>? xmlConverters = null, ImportLimits? limits = null,
        CancellationToken cancel = default, string? projectName = null)
    {
        using var plan = Collect(sources, limits ?? ImportLimits.Default, cancel, out string name);
        name = projectName ?? plan.Name ?? name;
        string folder = FreeFolder(projectsFolder, name);
        // "name 2" when "name" is taken: the resource name differs too, so that both exports can sit on one server.
        if (!string.Equals(Path.GetFileName(folder), MapProject.ToFolderName(name), StringComparison.Ordinal))
            name = Path.GetFileName(folder);
        var project = MapProject.Create(folder, name, mapVersion, lastDlcPack);
        try
        {
            return Copy(plan, project, xmlConverters);
        }
        catch
        {
            // No half-imported project left behind.
            try
            {
                Directory.Delete(project.Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    // Adds files to an existing project (a new export from Blender...): a file of the same name in its stream folder is
    // replaced.
    public static ImportResult AddToProject(IReadOnlyList<string> sources, MapProject project,
        IReadOnlyDictionary<string, Func<XmlExport, byte[]>>? xmlConverters = null, ImportLimits? limits = null,
        CancellationToken cancel = default)
    {
        using var plan = Collect(sources, limits ?? ImportLimits.Default, cancel, out _);
        Directory.CreateDirectory(project.StreamFolder);
        return Copy(plan, project, xmlConverters);
    }

    // The files to import; name: that of the first folder or archive, or of the folder of the first single file.
    private static Plan Collect(IReadOnlyList<string> sources, ImportLimits limits, CancellationToken cancel, out string name)
    {
        var plan = new Plan(limits, cancel);
        name = "";
        try
        {
            foreach (string path in sources)
            {
                string source = Path.GetFullPath(path.TrimEnd('\\', '/'));
                string sourceName;
                if (File.Exists(source) && IsArchive(source))
                {
                    AddArchive(plan, source);
                    sourceName = Path.GetFileNameWithoutExtension(source);
                }
                else if (File.Exists(source))
                {
                    string fileName = Path.GetFileName(source);
                    if (!IsImported(fileName))
                        throw new InvalidDataException(L($"{fileName} n'est ni un fichier de carte ni un export XML."));
                    string directory = Path.GetDirectoryName(source)!;
                    plan.Add(fileName, fileName, () => File.OpenRead(source), Sibling(plan, directory));
                    sourceName = Path.GetFileName(directory);
                }
                else if (Directory.Exists(source))
                {
                    // A folder named "stream" is not a good project name: take its parent's.
                    sourceName = Path.GetFileName(source);
                    if (string.Equals(sourceName, FiveMResource.StreamFolderName, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(source) is { } parent)
                        sourceName = Path.GetFileName(parent);
                    if (OivPackage.IsPackageFolder(source))
                        AddPackageFolder(plan, source);
                    else
                        AddFolder(plan, source);
                }
                else
                    throw new InvalidDataException(L("Choisis un dossier, un mod OpenIV (.oiv) ou une archive .zip."));
                if (name.Length == 0)
                    name = sourceName;
            }
            if (plan.Files.Count == 0)
                throw new InvalidDataException(L("Aucun fichier de carte (.ymap, .ybn, .ytyp, .ydr..., ou leur export XML) ni mod OpenIV (.oiv) à importer ici."));
            return plan;
        }
        catch (InvalidDataException ex) when (ReadLimits.IsBudgetSpent(ex))
        {
            plan.Dispose();
            throw BudgetSpent(plan, ex);
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    private static InvalidDataException BudgetSpent(Plan plan, Exception ex) =>
        new(L($"Le mapping dépasse {plan.Limits.Total >> 30} Go une fois décompressé : import arrêté (archive abîmée ?)."), ex);

    private static string TooLarge(string sourceName, long limit) => L($"{sourceName} (trop grand : plus de {limit >> 20} Mo)");

    // Folder of the project where an import is prepared, beside the files it will replace (same disk: moved in place).
    private const string StagingPrefix = ".noderunner-import-";

    // Everything is converted and written into a folder of the project first, with the files left out listed; then the
    // files of the project are all replaced together (FileBatch): a failure while preparing changes nothing, a failure
    // while replacing puts back every original.
    private static ImportResult Copy(Plan plan, MapProject project, IReadOnlyDictionary<string, Func<XmlExport, byte[]>>? xmlConverters)
    {
        RemoveStaging(project.Folder);
        string staging = Path.Combine(project.Folder, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            var prepared = Prepare(plan, project, xmlConverters, staging);
            var batch = new FileBatch();
            foreach (var (from, to) in prepared.Moves)
                batch.MoveOver(from, to);
            if (plan.ExtraLines.Count > 0)
                batch.WriteText(ResourceExtras.LinesPath(project.Folder), ResourceExtras.LinesText(project.Folder, plan.ExtraLines));
            try
            {
                batch.Commit();
            }
            catch (FileBatchException ex) when (ex.NotRestored.Count > 0)
            {
                throw new IOException(L($"Import interrompu : {ex.InnerException?.Message}\nCes fichiers du projet n'ont pas pu être remis comme avant (leur ancienne version est à côté, en .nrbak) : {string.Join(", ", ex.NotRestored)}"), ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(L($"{ex.Message}\nRien n'a été changé dans le projet."), ex);
            }
            return prepared.Result;
        }
        catch (InvalidDataException ex) when (ReadLimits.IsBudgetSpent(ex))
        {
            throw BudgetSpent(plan, ex);
        }
        finally
        {
            DeleteFolder(staging);
        }
    }

    // An import stopped by a crash leaves its folder: never used again.
    private static void RemoveStaging(string projectFolder)
    {
        if (!Directory.Exists(projectFolder))
            return;
        foreach (var folder in Directory.GetDirectories(projectFolder, StagingPrefix + "*"))
            DeleteFolder(folder);
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed by the next import into this project.
        }
    }

    private sealed record Prepared(ImportResult Result, List<(string From, string To)> Moves);

    private static Prepared Prepare(Plan plan, MapProject project, IReadOnlyDictionary<string, Func<XmlExport, byte[]>>? xmlConverters, string staging)
    {
        var locked = new List<string>();
        var moves = new List<(string From, string To)>();
        int copied = 0, converted = 0, replaced = 0;
        string stagedStream = Path.Combine(staging, "stream");
        Directory.CreateDirectory(stagedStream);
        foreach (var (file, sourceName, open, readSibling) in plan.Files)
        {
            string target = Path.Combine(project.StreamFolder, file);
            string temporary = Path.Combine(stagedStream, file);
            bool existed = File.Exists(target);
            try
            {
                if (IsXmlExport(sourceName))
                {
                    if (xmlConverters?.GetValueOrDefault(Path.GetExtension(file).ToLowerInvariant()) is not { } convert)
                    {
                        plan.Ignored.Add(L($"{sourceName} (XML pas encore pris en charge)"));
                        continue;
                    }
                    byte[] bytes;
                    try
                    {
                        string xml;
                        byte[] text;
                        using (var input = open())
                            text = ReadLimits.ReadAll(input, plan.Limits.XmlExport, sourceName, 0, plan.Budget, plan.Cancel);
                        using (var reader = new StreamReader(new MemoryStream(text)))
                            xml = reader.ReadToEnd();
                        bytes = convert(new XmlExport(sourceName, xml, readSibling));
                    }
                    catch (InvalidDataException ex) when (ReadLimits.LimitOf(ex) is { } limit)
                    {
                        plan.Ignored.Add(TooLarge(sourceName, limit));
                        continue;
                    }
                    catch (Exception ex) when (ex is not (OutOfMemoryException or IOException or UnauthorizedAccessException or OperationCanceledException)
                        && !ReadLimits.IsBudgetSpent(ex))
                    {
                        // Any unexpected XML (a field out of range...) only leaves that file out, never the whole import.
                        plan.Ignored.Add(L($"{sourceName} (conversion impossible : {ex.Message})"));
                        continue;
                    }
                    File.WriteAllBytes(temporary, bytes);
                    converted++;
                }
                else
                {
                    using var input = open();
                    using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write);
                    ReadLimits.Copy(input, output, plan.Limits.MapFile, sourceName, plan.Budget, plan.Cancel);
                }
            }
            catch (InvalidDataException ex) when (ReadLimits.LimitOf(ex) is { } limit)
            {
                // Only this file is left out.
                DeleteTemporary(temporary);
                plan.Ignored.Add(TooLarge(sourceName, limit));
                continue;
            }
            moves.Add((temporary, target));
            copied++;
            if (existed)
                replaced++;
            if (ProtectedFile.IsProtected(temporary))
                locked.Add(file);
        }
        int extras = PrepareExtras(plan, project, Path.Combine(staging, "resource"), moves);
        var result = new ImportResult(project, copied, plan.Duplicates, plan.Ignored, plan.Author)
            { Protected = locked, Converted = converted, Replaced = replaced, ResourceFiles = extras };
        return new Prepared(result, moves);
    }

    private static void DeleteTemporary(string temporary)
    {
        try
        {
            File.Delete(temporary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The data files of an imported resource go in the project's resource folder, with their manifest lines.
    private static int PrepareExtras(Plan plan, MapProject project, string staging, List<(string From, string To)> moves)
    {
        if (plan.ExtraLines.Count == 0)
            return 0;
        string folder = Path.Combine(project.Folder, ResourceExtras.FolderName);
        int copied = 0;
        foreach (var (relative, open) in plan.Extras)
        {
            string temporary = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(temporary)!);
            try
            {
                using var input = open();
                using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write);
                ReadLimits.Copy(input, output, plan.Limits.ResourceFile, relative, plan.Budget, plan.Cancel);
            }
            catch (InvalidDataException ex) when (ReadLimits.LimitOf(ex) is { } limit)
            {
                DeleteTemporary(temporary);
                plan.Ignored.Add(TooLarge(relative, limit));
                continue;
            }
            moves.Add((temporary, Path.Combine(folder, relative)));
            copied++;
        }
        return copied;
    }

    // Reads what a resource's manifest declares besides its stream folder (ResourceExtras).
    private static void AddResource(Plan plan, string manifestText, IReadOnlyCollection<string> files, Func<string, Func<Stream>> open)
    {
        var (kept, lines, leftOut) = ResourceExtras.Select(ResourceExtras.Parse(manifestText), files);
        plan.Ignored.AddRange(leftOut);
        if (lines.Count == 0)
            return;
        foreach (string file in kept.Where(IsSafeRelative))
            plan.Extras.Add((file, open(file)));
        plan.ExtraLines.AddRange(lines);
    }

    // The folder holding a resource's manifest: the folder itself, or the parent of a "stream" folder.
    private static void AddResourceFolder(Plan plan, string folder)
    {
        string root = folder;
        if (!ManifestIn(root, out string? manifest)
            && string.Equals(Path.GetFileName(folder), FiveMResource.StreamFolderName, StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(folder) is { } parent)
        {
            root = parent;
            ManifestIn(root, out manifest);
        }
        if (manifest is null)
            return;
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).ToList();
        AddResource(plan, plan.ReadText(File.OpenRead(manifest), Path.GetFileName(manifest)), files,
            relative => () => File.OpenRead(Path.Combine(root, relative)));
    }

    private static bool ManifestIn(string folder, out string? manifest)
    {
        manifest = Directory.EnumerateFiles(folder).FirstOrDefault(f => ResourceExtras.IsManifest(Path.GetFileName(f)));
        return manifest is not null;
    }

    // Reads a file by path relative to a folder (the images of a .ytd.xml...).
    private static Func<string, byte[]?> Sibling(Plan plan, string directory) => relative =>
    {
        if (!IsSafeRelative(relative))
            return null;
        string sibling = Path.Combine(directory, relative);
        return File.Exists(sibling) ? plan.ReadSmall(File.OpenRead(sibling), relative) : null;
    };

    // Loose files first; a folder without any (a downloaded mod: readme + .oiv) takes the packages inside it.
    private static void AddFolder(Plan plan, string folder)
    {
        var (files, duplicates) = FindFiles(folder, withXmlExports: true);
        foreach (var file in files)
            plan.Add(Path.GetFileName(file), Path.GetRelativePath(folder, file), () => File.OpenRead(file), Sibling(plan, Path.GetDirectoryName(file)!));
        plan.Duplicates.AddRange(duplicates);
        if (files.Count > 0)
        {
            AddResourceFolder(plan, folder);
            return;
        }
        foreach (var archive in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(IsArchive).Order(StringComparer.OrdinalIgnoreCase))
            AddArchive(plan, archive);
    }

    private static void AddPackageFolder(Plan plan, string folder)
    {
        var package = ReadPackage(plan, plan.ReadText(File.OpenRead(Path.Combine(folder, OivPackage.AssemblyFileName)), OivPackage.AssemblyFileName));
        string content = Path.GetFullPath(Path.Combine(folder, OivPackage.ContentFolderName)) + Path.DirectorySeparatorChar;
        foreach (var entry in package.Entries)
        {
            string file = Path.GetFullPath(Path.Combine(content, entry.Source));
            if (!file.StartsWith(content, StringComparison.OrdinalIgnoreCase))
                plan.Ignored.Add(L($"{entry.Name} (chemin refusé : {entry.Source})"));
            else if (File.Exists(file))
                plan.Add(entry.Name, entry.Source, () => File.OpenRead(file));
            else
                plan.Ignored.Add(L($"{entry.Name} (absent du paquet)"));
        }
    }

    private static void AddArchive(Plan plan, string path)
    {
        ZipArchive zip;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(L($"{Path.GetFileName(path)} n'est pas une archive lisible : {ex.Message}"), ex);
        }
        plan.Archives.Add(zip);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
            entries.TryAdd(OivPackage.NormalizePath(entry.FullName), entry);
        string archive = Path.GetFileName(path);

        if (entries.TryGetValue(OivPackage.AssemblyFileName, out var assembly))
        {
            var package = ReadPackage(plan, plan.ReadText(assembly.Open(), $"{archive} : {assembly.FullName}"));
            foreach (var item in package.Entries)
            {
                if (entries.TryGetValue(OivPackage.NormalizePath($"{OivPackage.ContentFolderName}/{item.Source}"), out var file))
                    plan.Add(item.Name, $"{archive} : {item.Source}", file.Open);
                else
                    plan.Ignored.Add(L($"{item.Name} (absent du paquet)"));
            }
            return;
        }
        // A zipped resource: the shallowest manifest gives its folder.
        if (entries.Keys.Where(k => ResourceExtras.IsManifest(Path.GetFileName(k))).OrderBy(k => k.Count(c => c == '/')).FirstOrDefault() is { } manifestKey)
        {
            string root = manifestKey[..^Path.GetFileName(manifestKey).Length];
            string manifestText = plan.ReadText(entries[manifestKey].Open(), $"{archive} : {manifestKey}");
            var inside = entries.Keys.Where(k => k.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !k.EndsWith('/'))
                .Select(k => k[root.Length..]).ToList();
            AddResource(plan, manifestText, inside, relative => entries[OivPackage.NormalizePath(root + relative)].Open);
        }
        foreach (var entry in zip.Entries.Where(e => e.Name.Length > 0 && IsImported(e.Name)).OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            string directory = OivPackage.NormalizePath(entry.FullName)[..^entry.Name.Length];
            plan.Add(entry.Name, $"{archive} : {entry.FullName}", entry.Open, relative =>
            {
                if (!IsSafeRelative(relative) || !entries.TryGetValue(OivPackage.NormalizePath(directory + relative), out var sibling))
                    return null;
                return plan.ReadSmall(sibling.Open(), $"{archive} : {sibling.FullName}");
            });
        }
    }

    private static bool IsSafeRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('/', '\\').Contains("..");

    private static OivPackage ReadPackage(Plan plan, string xml)
    {
        var package = OivPackage.Parse(xml, IsStreamed);
        plan.Name ??= package.Name;
        plan.Author ??= package.Author;
        plan.Ignored.AddRange(package.Ignored);
        return package;
    }
}
