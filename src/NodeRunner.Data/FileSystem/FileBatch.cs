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

    // Applies every step, or none: on failure, throws the error once all that was changed is back as it was. When even
    // that fails, the IOException says which files and where their previous content is (TargetName.nrbak).
    public void Commit()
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
                throw new IOException($"{ex.Message} ; {string.Join(", ", left)}", ex);
            throw;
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
