using NodeRunner.Data.Installation.Sources;

namespace NodeRunner.Data.Installation;

// Finds a Red Dead Redemption installation (PC version): Steam libraries, then the default folders of the Rockstar
// launcher. The game folder holds RDR.exe and its "game" folder of archives.
public static class RdrInstallLocator
{
    public const string Executable = "RDR.exe";

    public static bool IsGameFolder(string? folder)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, Executable))
                && Directory.Exists(Path.Combine(folder, "game"));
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
            yield return Path.Combine(library, "steamapps", "common", "Red Dead Redemption");

        foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            yield return Path.Combine(root, "Rockstar Games", "Red Dead Redemption");
            yield return Path.Combine(root, "Red Dead Redemption");
            yield return Path.Combine(root, "Steam", "steamapps", "common", "Red Dead Redemption");
            yield return Path.Combine(root, "Epic Games", "RedDeadRedemption");
        }
    }
}
