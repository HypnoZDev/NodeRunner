using NodeRunner.Editor;

namespace NodeRunner.App.Online;

// Puts the host's project, received by a guest, in place of the copy kept from an earlier session: extracted and read
// back in a folder of its own, then swapped in; the previous copy is set aside until the project has opened, and put
// back if anything fails. Sync clients (OneDrive, Dropbox...) briefly hold freshly written folders: moves and deletes
// are tried again, and a copy is used where a move keeps failing.
internal static class SnapshotFolders
{
    internal sealed record Swap(string Folder, string? Previous);

    private const string IncomingPrefix = ".incoming";
    private const string CopyPrefix = ".copy";
    private const string PreviousPrefix = ".previous";

    internal static void Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    private static void DeleteFolder(string folder) => Retry(() =>
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    });

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            DeleteFolder(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed at the next session.
        }
    }

    internal static void MoveFolder(string from, string to) => Retry(() => Directory.Move(from, to));

    internal static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            Retry(() => File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true));
    }

    // move / copy: tests only, to make a step fail.
    public static Swap Put(string online, string name, byte[] projectZip, long maxBytes, int maxFiles,
        Action<string, string>? move = null, Action<string, string>? copy = null, CancellationToken cancel = default)
    {
        move ??= MoveFolder;
        copy ??= CopyFolder;
        Directory.CreateDirectory(online);
        CleanLeftovers(online);
        string folder = Path.Combine(online, name);
        string id = Guid.NewGuid().ToString("N")[..8];
        string incoming = Path.Combine(online, $"{IncomingPrefix}-{id}");
        string aside = Path.Combine(online, $"{CopyPrefix}-{id}");
        string previous = Path.Combine(online, $"{PreviousPrefix}-{id}");
        try
        {
            using (var zip = new MemoryStream(projectZip, writable: false))
                SafeZip.Extract(zip, incoming, maxBytes, maxFiles, cancel);
            // Readable before anything is replaced.
            try
            {
                MapProject.Load(incoming);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                throw new InvalidDataException(ex.Message, ex);
            }

            // Stopped (session left) only before anything is replaced.
            cancel.ThrowIfCancellationRequested();
            bool hadPrevious = Directory.Exists(folder);
            if (hadPrevious)
                move(folder, previous);
            try
            {
                try
                {
                    move(incoming, folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A complete copy first, beside it; copied into place only if it cannot be moved either.
                    copy(incoming, aside);
                    try
                    {
                        move(aside, folder);
                    }
                    catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                    {
                        copy(aside, folder);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var swap = new Swap(folder, hadPrevious ? previous : null);
                if (Restore(swap) is { } kept)
                    throw new IOException($"{ex.Message} {kept}", ex);
                throw;
            }
            return new Swap(folder, hadPrevious ? previous : null);
        }
        finally
        {
            TryDeleteFolder(incoming);
            TryDeleteFolder(aside);
        }
    }

    // The project opened: the previous copy goes.
    public static void Done(Swap swap)
    {
        if (swap.Previous is { } previous)
            TryDeleteFolder(previous);
    }

    // The previous copy back in place (or the new one removed when there was none). Returns, when it could not be put
    // back, where it is kept.
    public static string? Restore(Swap swap)
    {
        try
        {
            DeleteFolder(swap.Folder);
            if (swap.Previous is { } previous)
                MoveFolder(previous, swap.Folder);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return swap.Previous is { } previous && Directory.Exists(previous)
                ? L($"La copie précédente du projet n'a pas pu être remise en place, elle est gardée ici : {previous}")
                : null;
        }
    }

    // Folders left by an interrupted session; a set-aside previous copy is never removed here (it may be the only one).
    private static void CleanLeftovers(string online)
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(online))
            {
                string name = Path.GetFileName(dir);
                if (name.StartsWith(IncomingPrefix, StringComparison.OrdinalIgnoreCase) || name.StartsWith(CopyPrefix, StringComparison.OrdinalIgnoreCase))
                    TryDeleteFolder(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
