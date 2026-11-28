using System.Text;

namespace NodeRunner.Data.FileSystem;

// Files that must change together (binary files and the notes describing them): every new content is first written
// beside its target, then all are swapped in; when one cannot be, those already changed are put back, so that the
// folders are left as they were. A later step on the same target replaces the earlier one.
public sealed class FileBatch
{
    private enum Kind { Write, Delete, Move, CopyIfMissing }

    private sealed record Step(Kind Kind, string Target, byte[]? Bytes = null, string? From = null);

    private readonly List<Step> _steps = [];

    internal const string BackupExtension = ".nrbak";

    public int Count => _steps.Count;

    public IEnumerable<string> Targets => _steps.Select(s => s.Target);

    public void Write(string path, byte[] bytes) => Add(new Step(Kind.Write, Path.GetFullPath(path), bytes));

    public void WriteText(string path, string text) => Write(path, new UTF8Encoding(false).GetBytes(text));

    // Nothing happens when the file does not exist.
    public void Delete(string path) => Add(new Step(Kind.Delete, Path.GetFullPath(path)));

    // Puts from in place of to (from no longer exists afterwards).
    public void MoveOver(string from, string to) => Add(new Step(Kind.Move, Path.GetFullPath(to), From: Path.GetFullPath(from)));

    // Keeps a copy of from at to, unless to already exists (a first version kept once).
    public void CopyIfMissing(string from, string to) => Add(new Step(Kind.CopyIfMissing, Path.GetFullPath(to), From: Path.GetFullPath(from)));

    private void Add(Step step)
    {
        _steps.RemoveAll(s => string.Equals(s.Target, step.Target, StringComparison.OrdinalIgnoreCase));
        _steps.Add(step);
    }

    // --- Kept for later (rescue copy): the steps and the new contents in a folder, applied by another session ---

    private const string ListFileName = "batch.txt";

    // Writes the batch into folder (replaced as a whole: a half-written batch is never left as the folder). Header: a
    // line read back by Load (what the batch is for).
    public void Store(string folder, string header)
    {
        string full = Path.GetFullPath(folder);
        string partial = full + ".tmp";
        string previous = full + ".old";
        if (Directory.Exists(partial))
            Directory.Delete(partial, recursive: true);
        Directory.CreateDirectory(partial);
        var lines = new List<string> { header };
        for (int i = 0; i < _steps.Count; i++)
        {
            var step = _steps[i];
            switch (step.Kind)
            {
                case Kind.Write:
                    File.WriteAllBytes(Path.Combine(partial, $"{i}.bin"), step.Bytes!);
                    lines.Add($"W|{step.Target}|{i}.bin");
                    break;
                case Kind.Delete:
                    lines.Add($"D|{step.Target}");
                    break;
                case Kind.Move:
                    lines.Add($"M|{step.Target}|{step.From}");
                    break;
                case Kind.CopyIfMissing:
                    lines.Add($"C|{step.Target}|{step.From}");
                    break;
            }
        }
        using (var stream = new FileStream(Path.Combine(partial, ListFileName), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(string.Join("\n", lines)));
            stream.Flush(flushToDisk: true);
        }
        if (Directory.Exists(previous))
            Directory.Delete(previous, recursive: true);
        if (Directory.Exists(full))
            Directory.Move(full, previous);
        Directory.Move(partial, full);
        if (Directory.Exists(previous))
            Directory.Delete(previous, recursive: true);
    }

    // The folder written by Store (or the previous one, when a Store stopped before putting the new one in place); null
    // when there is none. Throws InvalidDataException when it is damaged.
    public static FileBatch? Load(string folder, out string header)
    {
        header = "";
        string full = Path.GetFullPath(folder);
        if (!File.Exists(Path.Combine(full, ListFileName)))
            full += ".old";
        string list = Path.Combine(full, ListFileName);
        if (!File.Exists(list))
            return null;
        var lines = File.ReadAllText(list).Split('\n');
        header = lines[0];
        var batch = new FileBatch();
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('|');
            if (parts.Length < 2 || !Path.IsPathFullyQualified(parts[1]))
                throw new InvalidDataException(line);
            switch (parts[0])
            {
                case "W" when parts.Length == 3 && File.Exists(Path.Combine(full, parts[2])):
                    batch.Write(parts[1], File.ReadAllBytes(Path.Combine(full, parts[2])));
                    break;
                case "D" when parts.Length == 2:
                    batch.Delete(parts[1]);
                    break;
                case "M" when parts.Length == 3 && Path.IsPathFullyQualified(parts[2]):
                    batch.MoveOver(parts[2], parts[1]);
                    break;
                case "C" when parts.Length == 3 && Path.IsPathFullyQualified(parts[2]):
                    batch.CopyIfMissing(parts[2], parts[1]);
                    break;
                default:
                    throw new InvalidDataException(line);
            }
        }
        return batch;
    }

    public static void Remove(string folder)
    {
        string full = Path.GetFullPath(folder);
        foreach (var path in new[] { full, full + ".old", full + ".tmp" })
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    public static bool Exists(string folder) =>
        File.Exists(Path.Combine(folder, ListFileName)) || File.Exists(Path.Combine(folder + ".old", ListFileName));

    // Applies every step, or none: on failure, throws the error once all that was changed is back as it was. When even
    // that fails, the IOException says which files and where their previous content is (TargetName.nrbak).
    // keepPrevious: a folder where the files replaced or removed are kept (numbered), instead of being thrown away.
    public void Commit(string? keepPrevious = null)
    {
        var staged = new List<string>();
        var done = new List<(Step Step, string? Backup, bool Placed)>();
        try
        {
            // 1. Everything new on the disk beside its target, before any target is touched.
            var active = new List<Step>();
            foreach (var step in _steps)
            {
                if (step.Kind == Kind.CopyIfMissing && File.Exists(step.Target))
                    continue;
                if (step.Kind == Kind.Delete && !File.Exists(step.Target))
                    continue;
                if (step.Kind is Kind.Write or Kind.CopyIfMissing)
                {
                    string temporary = step.Target + ".tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(step.Target)!);
                    staged.Add(temporary);
                    using var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
                    if (step.Kind == Kind.Write)
                        stream.Write(step.Bytes);
                    else
                    {
                        using var source = new FileStream(step.From!, FileMode.Open, FileAccess.Read, FileShare.Read);
                        source.CopyTo(stream);
                    }
                    stream.Flush(flushToDisk: true);
                }
                active.Add(step);
            }

            // 2. The swap: the previous content of each target set aside, then the new one put in its place.
            foreach (var step in active)
            {
                string? backup = null;
                if (File.Exists(step.Target))
                {
                    backup = step.Target + BackupExtension;
                    File.Move(step.Target, backup, overwrite: true);
                }
                done.Add((step, backup, false));
                switch (step.Kind)
                {
                    case Kind.Write or Kind.CopyIfMissing:
                        File.Move(step.Target + ".tmp", step.Target);
                        staged.Remove(step.Target + ".tmp");
                        break;
                    case Kind.Move:
                        Directory.CreateDirectory(Path.GetDirectoryName(step.Target)!);
                        File.Move(step.From!, step.Target);
                        break;
                }
                done[^1] = (step, backup, step.Kind != Kind.Delete);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var left = PutBack(done);
            DeleteQuietly(staged);
            if (left.Count > 0)
                throw new FileBatchException($"{ex.Message} ; {string.Join(", ", left)}", left, ex);
            throw;
        }
        if (keepPrevious is not null)
        {
            int n = 0;
            foreach (var backup in done.Select(d => d.Backup).OfType<string>())
            {
                try
                {
                    Directory.CreateDirectory(keepPrevious);
                    File.Move(backup, Path.Combine(keepPrevious, $"{++n}-{Path.GetFileNameWithoutExtension(backup)}"), overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left beside the file, as TargetName.nrbak.
                }
            }
            return;
        }
        DeleteQuietly(done.Select(d => d.Backup).OfType<string>());
    }

    // The files that could not be put back (with where their previous content is).
    private static List<string> PutBack(List<(Step Step, string? Backup, bool Placed)> done)
    {
        var left = new List<string>();
        for (int i = done.Count - 1; i >= 0; i--)
        {
            var (step, backup, placed) = done[i];
            try
            {
                if (placed)
                {
                    if (step.Kind == Kind.Move)
                        File.Move(step.Target, step.From!);
                    else if (step.Kind != Kind.Delete)
                        File.Delete(step.Target);
                }
                if (backup is not null)
                    File.Move(backup, step.Target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left.Add(backup is not null ? $"{Path.GetFileName(step.Target)} -> {backup}" : Path.GetFileName(step.Target));
            }
        }
        return left;
    }

    private static void DeleteQuietly(IEnumerable<string> files)
    {
        foreach (var file in files.ToList())
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

// A batch that failed and could not put every file back.
public sealed class FileBatchException(string message, IReadOnlyList<string> notRestored, Exception inner) : IOException(message, inner)
{
    // "name -> backup path", or the name alone when there was no previous content.
    public IReadOnlyList<string> NotRestored { get; } = notRestored;
}
