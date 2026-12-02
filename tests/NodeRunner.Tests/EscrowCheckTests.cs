using NodeRunner.Editor;
using Xunit;

namespace NodeRunner.Tests;

public class EscrowCheckTests
{
    private static readonly byte[] Plain = "RSC7"u8.ToArray();
    private static readonly byte[] Locked = "FXAP"u8.ToArray();

    private static (string, long, byte[]) F(string path, byte[]? head = null, long bytes = 100) => (path, bytes, head ?? Plain);

    private static List<EscrowCheck.Kind> Kinds(EscrowCheck.Result result) => [.. result.Issues.Select(i => i.Kind)];

    [Fact]
    public void BeforeUpload_ModelsAndScriptsAreProtected_TexturesAndMapsAreNot()
    {
        var result = EscrowCheck.Check([F("fxmanifest.lua"), F("client.lua"), F("stream/a.ydr"), F("stream/b.yft"), F("stream/c.ydd"),
            F("stream/a.ytd"), F("stream/m.ymap"), F("stream/t.ytyp"), F("stream/a.ybn")], "fx_version 'cerulean'\nlua54 'yes'\n");

        Assert.False(result.Escrowed);
        Assert.Empty(result.Issues);
        Assert.Equal(["client.lua", "stream/a.ydr", "stream/b.yft", "stream/c.ydd"], result.Files.Where(f => f.Protected).Select(f => f.Path));
        Assert.DoesNotContain(result.Files, f => f.Path == "fxmanifest.lua");
    }

    [Fact]
    public void EscrowIgnore_FollowsFiveMPatterns()
    {
        string lua = """
            lua54 'yes'
            escrow_ignore {
                'stream/unlocked/**', -- open files
                'config.lua',
                'stream/none/*.ydr'
            }
            """;
        var result = EscrowCheck.Check([F("config.lua"), F("client.lua"), F("stream/locked/a.ydr"), F("stream/unlocked/meta/b.ydd"),
            F("stream/unlocked/c.ytd")], lua);

        Assert.Equal(["client.lua", "stream/locked/a.ydr"], result.Files.Where(f => f.Protected).Select(f => f.Path));
        Assert.Equal([EscrowCheck.Kind.ScriptLeftOpen, EscrowCheck.Kind.ModelLeftOpen, EscrowCheck.Kind.UnusedIgnore], Kinds(result));
        Assert.Equal("stream/none/*.ydr", result.Issues[^1].File);
    }

    [Fact]
    public void ScriptsToProtect_NeedLua54()
    {
        Assert.Equal([EscrowCheck.Kind.NoLua54], Kinds(EscrowCheck.Check([F("client.lua")], "fx_version 'cerulean'")));
        Assert.Empty(EscrowCheck.Check([F("client.lua")], "lua54 \"yes\"").Issues);
        // Nothing to protect: not needed.
        Assert.DoesNotContain(EscrowCheck.Check([F("client.lua")], "escrow_ignore { '*.lua' }").Issues, i => i.Kind == EscrowCheck.Kind.NoLua54);
    }

    [Fact]
    public void AnUploadOverOneGigabyte_IsRefused()
    {
        var result = EscrowCheck.Check([F("stream/a.ytd", bytes: 700L << 20), F("stream/b.ytd", bytes: 400L << 20)], "");
        Assert.Equal([EscrowCheck.Kind.TooLarge], Kinds(result));
    }

    [Fact]
    public void AnEscrowedResource_IsReadFromItsFirstBytes_AndNeedsItsAccessFile()
    {
        var files = new List<(string, long, byte[])> { F("stream/locked/a.ydr", Locked), F("ipl.lua", Locked), F("stream/unlocked/b.ydd"), F("stream/c.ytd") };
        var missing = EscrowCheck.Check(files, "escrow_ignore { 'stream/unlocked/**' }");

        Assert.True(missing.Escrowed);
        Assert.Equal([EscrowCheck.Kind.NoAccessFile, EscrowCheck.Kind.ModelLeftOpen], Kinds(missing));
        Assert.Equal(["stream/locked/a.ydr", "ipl.lua"], missing.Files.Where(f => f.Protected).Select(f => f.Path));

        files.Add(F(".fxap", [1, 2, 3, 4]));
        Assert.Equal([EscrowCheck.Kind.ModelLeftOpen], Kinds(EscrowCheck.Check(files, "escrow_ignore { 'stream/unlocked/**' }")));
    }

    [Fact]
    public void NuiPages_AreNotProtected()
    {
        Assert.Contains(EscrowCheck.Kind.NuiPage, Kinds(EscrowCheck.Check([F("html/index.html")], "ui_page 'html/index.html'")));
    }
}
