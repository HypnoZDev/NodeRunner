using System.Text;
using NodeRunner.App.World;
using NodeRunner.Data.Installation;
using NodeRunner.Data.Native.Archives;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

// Installs into a synthetic game folder: mods\update\update.rpf (tables in clear) holding a dlclist.xml.
public sealed class SoloPackInstallerTests : IDisposable
{
    private const string List = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<SMandatoryPacksData>\r\n\t<Paths>\r\n\t\t<Item>dlcpacks:/mpBeach/</Item>\r\n\t\t<Item>dlcpacks:/other_mod/</Item>\r\n\t</Paths>\r\n</SMandatoryPacksData>\r\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "NodeRunnerTests", "solo-" + Guid.NewGuid().ToString("N"));
    private readonly GameInstallation _game;

    public SoloPackInstallerTests()
    {
        _game = new GameInstallation(_root, GameEdition.Legacy, "Test");
        WriteModsUpdate(Encoding.UTF8.GetBytes(List));
        SoloPackInstaller.StepReached = null;
    }

    public void Dispose()
    {
        SoloPackInstaller.StepReached = null;
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void InstallReinstallAndUninstall_KeepTheOtherEntries()
    {
        Install("v1");
        Assert.Equal(["ma_carte"], SoloPackInstaller.Installed(_game));
        Assert.Equal(["dlcpacks:/mpBeach/", "dlcpacks:/other_mod/", "dlcpacks:/ma_carte/"], DlcList.Entries(ReadList()));

        Install("v2");
        Assert.Equal("v2", PackVersion());
        Assert.Equal(3, DlcList.Entries(ReadList()).Count);
        Assert.False(File.Exists(PackFile + ".previous"));

        SoloPackInstaller.Uninstall(_game, "ma_carte");
        Assert.Equal(List, Encoding.UTF8.GetString(ReadList()));
        Assert.False(Directory.Exists(PackFolder));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(PackFolder)!));
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("placed")]
    public void AFirstInstallThatFails_LeavesNeitherPackNorEntry(string step)
    {
        FailAt(step);
        Assert.Throws<IOException>(() => Install("v1"));

        Assert.Equal(List, Encoding.UTF8.GetString(ReadList()));
        Assert.False(Directory.Exists(PackFolder));

        SoloPackInstaller.StepReached = null;
        Install("v1");
        Assert.Equal(["ma_carte"], SoloPackInstaller.Installed(_game));
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("placed")]
    public void AReinstallThatFails_KeepsThePreviousPack(string step)
    {
        Install("v1");
        var listed = ReadList();

        FailAt(step);
        Assert.Throws<IOException>(() => Install("v2"));

        Assert.Equal("v1", PackVersion());
        Assert.Equal(listed, ReadList());
        Assert.Equal([SoloPack.ArchiveName], Directory.GetFiles(PackFolder).Select(Path.GetFileName));

        SoloPackInstaller.StepReached = null;
        Install("v2");
        Assert.Equal("v2", PackVersion());
    }

    [Fact]
    public void AnErrorAfterTheListIsWritten_KeepsTheInstall()
    {
        FailAt("listed");
        Install("v1");

        Assert.Equal(["ma_carte"], SoloPackInstaller.Installed(_game));
        Assert.Equal("v1", PackVersion());
    }

    [Fact]
    public void AnUnreadableList_IsRefusedBeforeAnythingIsCopied()
    {
        WriteModsUpdate(Encoding.UTF8.GetBytes("<SMandatoryPacksData><Paths><Item>dlcpacks:/mpBeach/</Item>"));

        Assert.Throws<InvalidDataException>(() => Install("v1"));
        Assert.False(Directory.Exists(PackFolder));
    }

    [Fact]
    public void AListThatCannotBeWritten_LeavesThePreviousPack()
    {
        Install("v1");
        string modsUpdate = SoloPackInstaller.ModsUpdate(_game);
        File.SetAttributes(modsUpdate, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Install("v2"));
            Assert.Throws<UnauthorizedAccessException>(() => SoloPackInstaller.Uninstall(_game, "ma_carte"));
        }
        finally
        {
            File.SetAttributes(modsUpdate, FileAttributes.Normal);
        }
        Assert.Equal("v1", PackVersion());
        Assert.Equal(["ma_carte"], SoloPackInstaller.Installed(_game));
    }

    [Fact]
    public void AnUninstallThatFails_PutsThePackBack()
    {
        Install("v1");
        var listed = ReadList();

        FailAt("moved");
        Assert.Throws<IOException>(() => SoloPackInstaller.Uninstall(_game, "ma_carte"));
        Assert.Equal(listed, ReadList());
        Assert.Equal("v1", PackVersion());

        SoloPackInstaller.StepReached = null;
        SoloPackInstaller.Uninstall(_game, "ma_carte");
        Assert.Empty(SoloPackInstaller.Installed(_game));
        Assert.False(Directory.Exists(PackFolder));
    }

    [Fact]
    public void APackInUse_StopsTheUninstallBeforeTheListChanges()
    {
        Install("v1");
        var listed = ReadList();

        using (File.Open(PackFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => SoloPackInstaller.Uninstall(_game, "ma_carte"));
        Assert.Equal(listed, ReadList());
        Assert.Equal("v1", PackVersion());

        SoloPackInstaller.Uninstall(_game, "ma_carte");
        Assert.Empty(SoloPackInstaller.Installed(_game));
    }

    [Fact]
    public void WorkCutShortByACrash_IsFinishedByTheNextRun()
    {
        Install("v1");
        string packs = Path.GetDirectoryName(PackFolder)!;

        // Install stopped after the old pack was set aside: it comes back.
        File.Move(PackFile, PackFile + ".previous");
        File.WriteAllText(PackFile + ".tmp", "half");
        // Uninstall stopped after its folder was moved aside, list unchanged: it comes back too.
        Install("v1", "autre");
        Directory.Move(Path.Combine(packs, "autre"), Path.Combine(packs, "autre.nrremoved-12345678"));
        // Uninstall whose cleanup failed, list already without the pack: the folder goes.
        Directory.CreateDirectory(Path.Combine(packs, "vieux.nrremoved-87654321"));

        Assert.Equal(["ma_carte"], SoloPackInstaller.Installed(_game));
        SoloPackInstaller.Uninstall(_game, "ma_carte");

        Assert.Equal(["autre"], SoloPackInstaller.Installed(_game));
        Assert.Equal(["autre"], Directory.GetDirectories(packs).Select(Path.GetFileName));
        Assert.Equal(["dlcpacks:/mpBeach/", "dlcpacks:/other_mod/", "dlcpacks:/autre/"], DlcList.Entries(ReadList()));
    }

    [Fact]
    public void ReplacingAFile_KeepsTheTableInMemoryUntilTheEntryIsOnDisk()
    {
        string modsUpdate = SoloPackInstaller.ModsUpdate(_game);
        var replaced = Encoding.UTF8.GetBytes(List.Replace("other_mod", "third"));
        using (var editor = new RpfEditor(modsUpdate))
        {
            editor.Replace(DlcList.PathInUpdate, replaced);
            Assert.Equal(replaced, editor.Read(DlcList.PathInUpdate));
        }
        Assert.Equal(replaced, ReadList());
    }

    private string PackFolder => SoloPackInstaller.PackFolder(_game, "ma_carte");

    private string PackFile => Path.Combine(PackFolder, SoloPack.ArchiveName);

    private static void FailAt(string wanted) =>
        SoloPackInstaller.StepReached = step =>
        {
            if (step == wanted)
                throw new IOException($"panne provoquée : {step}");
        };

    private void Install(string version, string name = "ma_carte")
    {
        var writer = new RpfWriter();
        writer.Add(SoloPack.SetupFileName, Encoding.UTF8.GetBytes(SoloPack.BuildSetup(name, 100, new DateTime(2026, 11, 28))));
        writer.Add("version.txt", Encoding.UTF8.GetBytes(version));
        string temp = Path.Combine(_root, "export-" + Guid.NewGuid().ToString("N") + ".rpf");
        writer.Write(temp);
        SoloPackInstaller.Install(_game, temp, name, new Progress());
        File.Delete(temp);
    }

    private string PackVersion()
    {
        using var editor = new RpfEditor(PackFile, writable: false);
        return Encoding.UTF8.GetString(editor.Read("version.txt")!);
    }

    private byte[] ReadList()
    {
        using var editor = new RpfEditor(SoloPackInstaller.ModsUpdate(_game), writable: false);
        return editor.Read(DlcList.PathInUpdate)!;
    }

    private void WriteModsUpdate(byte[] list)
    {
        var writer = new RpfWriter();
        writer.Add("common/data/dlclist.xml", list);
        string path = SoloPackInstaller.ModsUpdate(_game);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        writer.Write(path);
    }

    private sealed class Progress : IProgress<string>
    {
        public void Report(string value)
        {
        }
    }
}
