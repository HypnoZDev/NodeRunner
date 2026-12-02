using System.IO.Compression;
using NodeRunner.Editor;
using Xunit;

namespace NodeRunner.Tests;

public class EscrowPackageTests
{
    [Fact]
    public void ModelsGoToLocked_EverythingElseStreamedToUnlocked()
    {
        var plan = EscrowPackage.Prepare("my_map", ["fxmanifest.lua", "stream/a.ydr", "stream/props/b.yft", "stream/c.ydd",
            "stream/a.ytd", "stream/m.ymap", "stream/props/t.ytyp", "stream/locked/old.ydr", "stream/unlocked/old.ybn"], "fx_version 'cerulean'\n");

        Assert.Equal([
            ("stream/a.ydr", "my_map/stream/locked/a.ydr"),
            ("stream/props/b.yft", "my_map/stream/locked/props/b.yft"),
            ("stream/c.ydd", "my_map/stream/locked/c.ydd"),
            ("stream/a.ytd", "my_map/stream/unlocked/a.ytd"),
            ("stream/m.ymap", "my_map/stream/unlocked/m.ymap"),
            ("stream/props/t.ytyp", "my_map/stream/unlocked/props/t.ytyp"),
            ("stream/locked/old.ydr", "my_map/stream/locked/old.ydr"),
            ("stream/unlocked/old.ybn", "my_map/stream/unlocked/old.ybn"),
        ], plan.Entries);
        Assert.Equal(["stream/unlocked/**"], plan.Kept);
        Assert.Contains("escrow_ignore {\n    'stream/unlocked/**',\n}", plan.Manifest);
        Assert.DoesNotContain("lua54", plan.Manifest);
    }

    [Fact]
    public void PathsNamedByTheManifest_FollowTheirFiles()
    {
        var plan = EscrowPackage.Prepare("r", ["stream/list.ytyp", "stream/a.ydr"],
            "data_file 'DLC_ITYP_REQUEST' 'stream/list.ytyp'\nfiles { \"stream/a.ydr\", 'audio/x.rel' }\n");

        Assert.Contains("'stream/unlocked/list.ytyp'", plan.Manifest);
        Assert.Contains("\"stream/locked/a.ydr\"", plan.Manifest);
        Assert.Contains("'audio/x.rel'", plan.Manifest);
    }

    [Fact]
    public void ConfigurationStaysReadable_OtherScriptsNeedLua54()
    {
        string lua = "fx_version 'cerulean'\nescrow_ignore {\n    'stream/old/**'\n}\nclient_scripts { 'config.lua', 'client.lua' }\n";
        var plan = EscrowPackage.Prepare("r", ["config.lua", "client.lua", "shared/config_doors.lua", "configs/x.lua"], lua);

        Assert.Equal(["config.lua", "shared/config_doors.lua", "configs/x.lua"], plan.OpenScripts);
        Assert.Equal(["config.lua", "shared/config_doors.lua", "configs/x.lua"], plan.Kept);
        Assert.DoesNotContain("stream/old", plan.Manifest);
        Assert.Contains("lua54 'yes'", plan.Manifest);
        Assert.Contains("client_scripts { 'config.lua', 'client.lua' }", plan.Manifest);
        Assert.Single(EscrowCheck.Check([.. new[] { "config.lua", "client.lua" }.Select(p => (p, 1L, new byte[4]))], plan.Manifest)
            .Files, f => f.Protected);
    }

    [Fact]
    public void NodeRunnerAndWindowsFiles_AreLeftOut()
    {
        var plan = EscrowPackage.Prepare("r", ["projet.json", "rapport-export.md", ".noderunner-files", ".noderunner-export/x/a.ydr",
            "stream/Thumbs.db", "stream/a.ydr.nrbak", ".fxap", "docs/rapport-notes.md", "stream/a.ydr"], "");

        Assert.Equal(["docs/rapport-notes.md", "stream/a.ydr"], plan.Entries.Select(e => e.Source));
        Assert.Equal(7, plan.LeftOut.Count);
    }

    [Fact]
    public void Write_PutsTheResourceInAFolderOfTheZip()
    {
        string folder = Path.Combine(Path.GetTempPath(), "nr-escrow-" + Guid.NewGuid().ToString("N"), "my_map");
        Directory.CreateDirectory(Path.Combine(folder, "stream"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "fxmanifest.lua"), "fx_version 'cerulean'\nthis_is_a_map 'yes'\n");
            File.WriteAllBytes(Path.Combine(folder, "stream", "a.ydr"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(folder, "stream", "a.ytd"), [4, 5]);
            var plan = EscrowPackage.Prepare("my_map", ["fxmanifest.lua", "stream/a.ydr", "stream/a.ytd"], File.ReadAllText(Path.Combine(folder, "fxmanifest.lua")));
            string zipPath = Path.Combine(Path.GetDirectoryName(folder)!, "out.zip");

            EscrowPackage.Write(folder, plan, zipPath);

            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Equal(["my_map/fxmanifest.lua", "my_map/stream/locked/a.ydr", "my_map/stream/unlocked/a.ytd"], zip.Entries.Select(e => e.FullName));
            using var reader = new StreamReader(zip.GetEntry("my_map/fxmanifest.lua")!.Open());
            Assert.Contains("'stream/unlocked/**'", reader.ReadToEnd());
            Assert.True(File.Exists(Path.Combine(folder, "stream", "a.ydr")));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }
}
