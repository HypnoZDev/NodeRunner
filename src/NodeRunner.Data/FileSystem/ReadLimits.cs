namespace NodeRunner.Data.FileSystem;

// Limits on what is read from files that come from elsewhere (game archives, mods, downloaded mappings, images): sizes
// are checked before anything is allocated and the bytes actually read are counted, so a damaged or hostile file fails
// cleanly instead of exhausting the memory or the disk. Each limit sits far above the largest valid file of its kind.
public static class ReadLimits
{
    // One file of an archive (RPF, .img), once decompressed. The largest of the game take a few hundred megabytes.
    public const long ArchivedFile = 1L << 30;

    // One streamed file of an imported mapping (.ydr, .ybn, .ymap...): same as in the game's archives.
    public const long MapFile = ArchivedFile;

    // One XML export (Sollumz, CodeWalker), read as text: the largest of terrains take some tens of megabytes.
    public const long XmlExport = 512L << 20;

    // A data file of an imported resource (sounds, .meta...) or an image next to an XML export.
    public const long ResourceFile = 512L << 20;

    // Everything a mapping import reads (a zip of a few megabytes may hold hundreds of gigabytes).
    public const long Import = 32L << 30;

    // An image file read as a texture, and its size once decoded (8192 x 8192 = 256 MB of pixels).
    public const long ImageFile = 512L << 20;
    public const long ImagePixels = 8192L * 8192;

    private const string LimitKey = "NodeRunner.ReadLimit";
    private const string BudgetKey = "NodeRunner.ReadBudget";

    // A file larger than its limit: only that file is refused.
    public static InvalidDataException TooLarge(string what, long limit) =>
        new($"{what} : trop grand (plus de {limit >> 20} Mo, fichier abîmé ?).") { Data = { [LimitKey] = limit } };

    // The shared budget is spent: the whole operation stops.
    public static InvalidDataException Spent(long limit) =>
        new($"Trop de données à lire (plus de {limit >> 30} Go une fois décompressées).") { Data = { [BudgetKey] = limit } };

    // The limit a file went over, if that is why ex was thrown.
    public static long? LimitOf(Exception ex) => ex.Data[LimitKey] as long?;

    public static bool IsBudgetSpent(Exception ex) => ex.Data.Contains(BudgetKey);

    // Throws if a size announced by a file is above max: called before allocating for it.
    public static void Check(long size, long max, string what)
    {
        if (size < 0 || size > max)
            throw TooLarge(what, max);
    }

    // The whole stream, at most max bytes: sizeHint (announced by the file, not trusted) only sizes the first buffer.
    public static byte[] ReadAll(Stream input, long max, string what, long sizeHint = 0, ReadBudget? budget = null,
        CancellationToken cancel = default)
    {
        using var output = new MemoryStream((int)Math.Clamp(sizeHint, 0, Math.Min(max, 32L << 20)));
        Copy(input, output, max, what, budget, cancel);
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }

    // Reads a file from disk, its size checked first.
    public static byte[] ReadFile(string path, long max, string what, ReadBudget? budget = null, CancellationToken cancel = default)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        Check(input.Length, max, what);
        return ReadAll(input, max, what, input.Length, budget, cancel);
    }

    // Copies at most max bytes; returns how many.
    public static long Copy(Stream input, Stream output, long max, string what, ReadBudget? budget = null,
        CancellationToken cancel = default)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            total += read;
            if (total > max)
                throw TooLarge(what, max);
            budget?.Take(read);
            output.Write(buffer, 0, read);
        }
        return total;
    }
}

// Bytes left for a whole operation (an import...), shared by every file it reads, from any thread.
public sealed class ReadBudget(long bytes)
{
    private long _left = bytes;

    public long Limit { get; } = bytes;

    public long Left => Interlocked.Read(ref _left);

    public void Take(long bytes)
    {
        if (Interlocked.Add(ref _left, -bytes) < 0)
            throw ReadLimits.Spent(Limit);
    }
}
