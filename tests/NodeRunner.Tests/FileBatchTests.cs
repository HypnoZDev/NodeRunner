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
    public void A_ybn_made_by_NodeRunner_goes_when_all_its_shapes_are_undone()
    {
        Write("stream/made.ybn", "made v1");
        string made = Path.Combine(_stream, "made.ybn");
        var batch = new FileBatch();
        AppState.PlanCollisionRemovals([@"x64\made.ybn"], _ => false, _ => made, _ => Path.Combine(_root, "originaux", "made.ybn"), _stream, batch,
            _ => true);
        batch.Commit();

        Assert.False(File.Exists(made));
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
            Assert.ThrowsAny<IOException>(() => batch.Commit());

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

// The rescue copy: changes since the last save replayed one by one when they can be, otherwise the files Ctrl+S would
// write, kept aside and put into the project after a crash.
public class RescueCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-rescue-" + Guid.NewGuid().ToString("N"));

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

    private sealed class Change(string name) : NodeRunner.Editor.IEdit
    {
        public string Description => name;
        public NodeRunner.Data.Maps.MapEntity? Subject => null;
        public void Undo() { }
        public void Redo() { }
    }

    [Fact]
    public void Changes_after_the_save_are_replayable_but_not_once_a_saved_one_is_undone()
    {
        var history = new NodeRunner.Editor.EditHistory();
        var a = new Change("a");
        var b = new Change("b");
        var c = new Change("c");
        var messages = new Dictionary<NodeRunner.Editor.IEdit, byte[]?> { [a] = [1], [b] = [2], [c] = [3] };
        history.Add(a);
        history.Add(b);
        history.MarkSaved();
        history.Add(c);

        var list = NodeRunner.App.World.AutoBackup.Replayable(history.Done, history.SavedTop, messages, _ => true);
        Assert.Equal(["c"], list!.Select(m => m.Description));

        history.Undo();
        history.Undo(); // b was saved: it cannot be replayed backwards.
        Assert.Null(NodeRunner.App.World.AutoBackup.Replayable(history.Done, history.SavedTop, messages, _ => true));

        // A new branch after the undo: still before the saved point.
        history.Add(new Change("d"));
        Assert.Null(NodeRunner.App.World.AutoBackup.Replayable(history.Done, history.SavedTop, messages, _ => true));
    }

    [Fact]
    public void A_change_without_message_needs_whole_files_but_a_view_only_one_is_skipped()
    {
        var a = new Change("a");
        var view = new Change("view");
        var messages = new Dictionary<NodeRunner.Editor.IEdit, byte[]?> { [a] = null };
        Assert.Null(NodeRunner.App.World.AutoBackup.Replayable([a], null, messages, _ => true));
        Assert.Null(NodeRunner.App.World.AutoBackup.Replayable([view], null, new Dictionary<NodeRunner.Editor.IEdit, byte[]?>(), _ => true));
        Assert.Empty(NodeRunner.App.World.AutoBackup.Replayable([view], null, new Dictionary<NodeRunner.Editor.IEdit, byte[]?>(), _ => false)!);
    }

    [Fact]
    public void Whole_files_kept_aside_are_put_into_the_project_after_a_restart_with_the_replaced_ones_kept()
    {
        // The project as saved by Ctrl+S, before the undo.
        string project = Path.Combine(_root, "projet");
        Write(project, "stream/a.ymap", "a saved");
        Write(project, "stream/b.ybn", "b saved");
        Write(project, "originaux/b.ybn", "b first");
        Write(project, "collisions.json", "json saved");
        string copy = Path.Combine(_root, "secours", "projet.nrsecours-fichiers");

        // The undo, copied: a.ymap as it is now, b.ybn back to its first version, no collision notes any more.
        var batch = new FileBatch();
        batch.WriteText(Path.Combine(project, "stream", "a.ymap"), "a undone");
        batch.MoveOver(Path.Combine(project, "originaux", "b.ybn"), Path.Combine(project, "stream", "b.ybn"));
        batch.Delete(Path.Combine(project, "collisions.json"));
        batch.Store(copy, "header");
        Assert.Equal("a saved", Read(project, "stream/a.ymap")); // Nothing in the project yet.

        // After the crash: read back and put in place.
        var found = FileBatch.Load(copy, out string header);
        Assert.Equal("header", header);
        string kept = Path.Combine(_root, "secours", "avant-reprise");
        found!.Commit(keepPrevious: kept);

        Assert.Equal("a undone", Read(project, "stream/a.ymap"));
        Assert.Equal("b first", Read(project, "stream/b.ybn"));
        Assert.False(File.Exists(Path.Combine(project, "collisions.json")));
        Assert.Equal(["a saved", "b saved", "json saved"], Directory.EnumerateFiles(kept).Select(File.ReadAllText).Order());
    }

    [Fact]
    public void A_copy_stored_again_replaces_the_previous_one_and_a_damaged_one_is_refused()
    {
        string copy = Path.Combine(_root, "copy");
        var first = new FileBatch();
        first.WriteText(Path.Combine(_root, "x.ymap"), "1");
        first.Store(copy, "one");
        var second = new FileBatch();
        second.WriteText(Path.Combine(_root, "y.ymap"), "2");
        second.Store(copy, "two");

        var loaded = FileBatch.Load(copy, out string header);
        Assert.Equal("two", header);
        Assert.Equal([Path.Combine(_root, "y.ymap")], loaded!.Targets);

        // Stopped between setting the previous copy aside and putting the new one in place: the previous one is used.
        Directory.Move(copy, copy + ".old");
        Assert.True(FileBatch.Exists(copy));
        Assert.NotNull(FileBatch.Load(copy, out _));

        File.AppendAllText(Path.Combine(copy + ".old", "batch.txt"), "\nW|relative/path|9.bin");
        Assert.Throws<InvalidDataException>(() => FileBatch.Load(copy, out _));
        FileBatch.Remove(copy);
        Assert.False(FileBatch.Exists(copy));
    }

    private static string Read(string folder, string relative) => File.ReadAllText(Path.Combine(folder, relative));

    private static void Write(string folder, string relative, string text)
    {
        string path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
