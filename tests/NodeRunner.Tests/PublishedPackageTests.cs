using System.IO.Compression;
using System.Text.RegularExpressions;
using NodeRunner.App;

namespace NodeRunner.Tests;

// The ZIP made by build/publish.ps1 (NODERUNNER_PACKAGE_ZIP), installed by the updater over an older installation as
// the "Update" button does.
public sealed class PublishedPackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-package-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [PackageFact]
    public void ThePublishedZipInstallsOverAnOlderVersion()
    {
        string zip = PackageFactAttribute.Zip
            ?? throw new InvalidOperationException("NODERUNNER_PACKAGE_REQUIRED is set but NODERUNNER_PACKAGE_ZIP names no file.");
        var match = Regex.Match(Path.GetFileName(zip), @"^NodeRunner-(?<version>\d+\.\d+\.\d+)-win-x64\.zip$");
        Assert.True(match.Success, $"unexpected file name: {Path.GetFileName(zip)}");
        string version = match.Groups["version"].Value;

        using (var archive = ZipFile.OpenRead(zip))
        {
            var names = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // At the root, where the updater and the program look for them; no user file inside.
            foreach (var expected in new[] { "NodeRunner.exe", "NodeRunner.dll", "NodeRunner.runtimeconfig.json", "NodeRunner.deps.json" })
                Assert.Contains(expected, names);
            Assert.DoesNotContain("settings.json", names);
            Assert.DoesNotContain("imgui.ini", names);
        }

        string app = Path.Combine(_root, "app");
        Directory.CreateDirectory(Path.Combine(app, "data"));
        File.WriteAllText(Path.Combine(app, "NodeRunner.exe"), "old exe");
        File.WriteAllText(Path.Combine(app, "NodeRunner.dll"), "old dll");
        File.WriteAllText(Path.Combine(app, "settings.json"), "mine");
        File.WriteAllText(Path.Combine(app, "data", "strings.txt"), "mine");

        Updater.Install(zip, app, version);

        Assert.NotEqual("old exe", File.ReadAllText(Path.Combine(app, "NodeRunner.exe")));
        Assert.Equal(version, System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(app, "NodeRunner.dll")).ProductVersion?.Split('+')[0]);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(app, "settings.json")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(app, "data", "strings.txt")));
        Assert.Equal(Updater.StartAction.Continue, Updater.Recover(app, _ => true, _ => { }));
        Updater.Confirm(app);
        Assert.False(Directory.Exists(Path.Combine(app, Updater.WorkFolderName)));
    }
}

// Skipped without a package, unless NODERUNNER_PACKAGE_REQUIRED says the run must check one.
public sealed class PackageFactAttribute : FactAttribute
{
    public static string? Zip => Environment.GetEnvironmentVariable("NODERUNNER_PACKAGE_ZIP") is { Length: > 0 } zip ? zip : null;

    public PackageFactAttribute()
    {
        if (Zip is null && Environment.GetEnvironmentVariable("NODERUNNER_PACKAGE_REQUIRED") is not { Length: > 0 })
            Skip = "No package: set NODERUNNER_PACKAGE_ZIP to a ZIP made by build/publish.ps1.";
    }
}
