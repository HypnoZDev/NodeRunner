using NodeRunner.App;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Tests;

// Ctrl+S writes a project's .ybn (or occluder) files and the notes describing them (collisions.json, occlusion.json)
// together: after a failure, the pair read back at the next opening is the previous one, never half of each.
public class FileBatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-batch-" + Guid.NewGuid().ToString("N"));
    private readonly string _stream;
    private readonly string _json;

    public FileBatchTests()
    {
        _stream = Path.Combine(_root, "stream");
        _json = Path.Combine(_root, "collisions.json");
        Write("stream/a.ybn", "a v1");
        Write("stream/b.ybn", "b v1");
        Write("collisions.json", "json v1");
    }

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

    private FileBatch NextVersion()
    {
        var batch = new FileBatch();
        batch.WriteText(Path.Combine(_stream, "a.ybn"), "a v2");
        batch.WriteText(Path.Combine(_stream, "b.ybn"), "b v2");
        batch.WriteText(Path.Combine(_stream, "c.ybn"), "c v2");
        batch.WriteText(_json, "json v2");
        return batch;
    }

    [Fact]
    public void Commit_writes_every_file()
    {
        NextVersion().Commit();

        Assert.Equal(["a v2", "b v2", "c v2", "json v2"], [Read("stream/a.ybn"), Read("stream/b.ybn"), Read("stream/c.ybn"), Read("collisions.json")]);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.nrbak", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_failure_on_the_second_ybn_leaves_the_previous_pair_and_a_retry_finishes()
    {
        using (File.Open(Path.Combine(_stream, "b.ybn"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => NextVersion().Commit());

        AssertPrevious();
        NextVersion().Commit(); // Ctrl+S again, once the file is free.
        Assert.Equal("b v2", Read("stream/b.ybn"));
        Assert.Equal("json v2", Read("collisions.json"));
    }

    [Fact]
    public void A_failure_while_replacing_the_notes_puts_the_ybn_files_back()
    {
        using (File.Open(_json, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => NextVersion().Commit());

        AssertPrevious();
    }

    [Fact]
    public void Undone_changes_of_an_imported_ybn_bring_its_first_version_back_and_a_games_file_leaves_the_project()
    {
        // own.ybn comes from an imported mapping, its first version kept aside; game.ybn is a game file saved before.
        Write("stream/own.ybn", "own edited");
        Write("originaux/own.ybn", "own first");
        Write("stream/game.ybn", "game edited");
        string own = Path.Combine(_stream, "own.ybn");
        var batch = new FileBatch();

        AppState.PlanCollisionRemovals([@"x64\own.ybn", @"x64\game.ybn", @"x64\a.ybn"], p => p.EndsWith("a.ybn"),
            p => p.EndsWith("own.ybn") ? own : null, _ => Path.Combine(_root, "originaux", "own.ybn"), _stream, batch);
        batch.WriteText(_json, "json v2");
        batch.Commit();

        Assert.Equal("own first", Read("stream/own.ybn"));
        Assert.False(File.Exists(Path.Combine(_root, "originaux", "own.ybn")));
        Assert.False(File.Exists(Path.Combine(_stream, "game.ybn")));
        Assert.Equal("a v1", Read("stream/a.ybn")); // Still edited: left to the writing of the new version.
    }

    [Fact]
    public void A_failed_restore_of_an_imported_ybn_keeps_its_first_version_aside()
    {
        Write("stream/own.ybn", "own edited");
        Write("originaux/own.ybn", "own first");
        string own = Path.Combine(_stream, "own.ybn");
        var batch = new FileBatch();
        AppState.PlanCollisionRemovals([@"x64\own.ybn"], _ => false, _ => own, _ => Path.Combine(_root, "originaux", "own.ybn"), _stream, batch);
        batch.WriteText(_json, "json v2");

        using (File.Open(_json, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(batch.Commit);

        Assert.Equal("own edited", Read("stream/own.ybn"));
        Assert.Equal("own first", Read("originaux/own.ybn"));
        Assert.Equal("json v1", Read("collisions.json"));
    }

    [Fact]
    public void Keeping_a_first_version_happens_once()
    {
        Write("originaux/a.ybn", "kept before");
        var batch = new FileBatch();
        batch.CopyIfMissing(Path.Combine(_stream, "a.ybn"), Path.Combine(_root, "originaux", "a.ybn"));
        batch.CopyIfMissing(Path.Combine(_stream, "b.ybn"), Path.Combine(_root, "originaux", "b.ybn"));
        batch.WriteText(Path.Combine(_stream, "b.ybn"), "b v2");
        batch.Commit();

        Assert.Equal("kept before", Read("originaux/a.ybn"));
        Assert.Equal("b v1", Read("originaux/b.ybn")); // Copied before b.ybn was replaced.
        Assert.Equal("b v2", Read("stream/b.ybn"));
    }

    private void AssertPrevious()
    {
        Assert.Equal("a v1", Read("stream/a.ybn"));
        Assert.Equal("b v1", Read("stream/b.ybn"));
        Assert.False(File.Exists(Path.Combine(_stream, "c.ybn")));
        Assert.Equal("json v1", Read("collisions.json"));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.nrbak", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    private void Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
