using NodeRunner.Data.Installation.Sources;

namespace NodeRunner.Data.Installation;

// Finds a Manhunt 2 installation (PC version): Steam libraries, then the default folders of the Rockstar installer.
// The game folder holds Manhunt2.exe and its "levels" folder.
public static class Manhunt2InstallLocator
{
    public const string Executable = "Manhunt2.exe";

    public static bool IsGameFolder(string? folder)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, Executable))
                && Directory.Exists(Path.Combine(folder, "levels"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string? Resolve(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return null;
        try
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim().Trim('"')));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return IsGameFolder(folder) ? folder : null;
    }

    public static string? Find()
    {
        foreach (string candidate in Candidates())
        {
            if (Resolve(candidate) is { } folder)
                return folder;
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        List<string> libraries;
        try
        {
            libraries = SteamSource.Libraries();
        }
        catch (Exception)
        {
            libraries = []; // A broken Steam config must never prevent startup.
        }
        foreach (string library in libraries)
            yield return Path.Combine(library, "steamapps", "common", "Manhunt 2");

        foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            yield return Path.Combine(root, "Rockstar Games", "Manhunt 2");
            yield return Path.Combine(root, "Manhunt 2");
            yield return Path.Combine(root, "Steam", "steamapps", "common", "Manhunt 2");
        }
        foreach (var drive in FixedDrives())
        {
            yield return Path.Combine(drive, "Games", "Manhunt 2");
            yield return Path.Combine(drive, "Jeux", "Manhunt 2");
            yield return Path.Combine(drive, "Manhunt 2");
        }
    }

    private static IEnumerable<string> FixedDrives()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var drive in drives)
        {
            bool ready;
            try
            {
                ready = drive.DriveType == DriveType.Fixed && drive.IsReady;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ready = false;
            }
            if (ready)
                yield return drive.RootDirectory.FullName;
        }
    }
}
