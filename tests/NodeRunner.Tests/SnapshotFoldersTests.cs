using System.IO.Compression;
using NodeRunner.App.Online;

namespace NodeRunner.Tests;

// A guest receives the host's project: the copy kept from an earlier session stays usable whatever fails.
public class SnapshotFoldersTests : IDisposable
{
    // NODERUNNER_SYNC_FOLDER: a folder kept by a sync client (OneDrive...) to run these tests in.
    private readonly string _online = Path.Combine(
        Environment.GetEnvironmentVariable("NODERUNNER_SYNC_FOLDER") is { Length: > 0 } sync ? sync : Path.GetTempPath(),
        "nr-online-" + Guid.NewGuid().ToString("N"));
    private string Folder => Path.Combine(_online, "Projet");

    public SnapshotFoldersTests()
    {
        Write(Folder, "projet.json", "{\"Name\":\"Projet\"}");
        Write(Folder, "stream/a.ymap", "previous");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_online, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void Write(string folder, string relative, string text)
    {
        string path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }
        return memory.ToArray();
    }

    private static byte[] NewProject() => Zip(("projet.json", "{\"Name\":\"Projet\"}"), ("stream/a.ymap", "new"), ("stream/b.ymap", "new"));

    private SnapshotFolders.Swap Put(byte[] zip, Action<string, string>? move = null, Action<string, string>? copy = null) =>
        SnapshotFolders.Put(_online, "Projet", zip, 1 << 20, 100, move, copy);

    private string Read(string relative) => File.ReadAllText(Path.Combine(Folder, relative));

    private void AssertPreviousOnly()
    {
        Assert.Equal("previous", Read("stream/a.ymap"));
        Assert.False(File.Exists(Path.Combine(Folder, "stream", "b.ymap")));
        Assert.Equal(["Projet"], Directory.EnumerateDirectories(_online).Select(Path.GetFileName));
    }

    [Fact]
    public void The_new_copy_replaces_the_previous_one_once_the_project_has_opened()
    {
        var swap = Put(NewProject());
        Assert.Equal("new", Read("stream/b.ymap"));
        Assert.True(Directory.Exists(swap.Previous)); // Until the project opens.

        SnapshotFolders.Done(swap);
        Assert.Equal(["Projet"], Directory.EnumerateDirectories(_online).Select(Path.GetFileName));
    }

    [Fact]
    public void A_project_that_does_not_open_brings_the_previous_copy_back()
    {
        var swap = Put(NewProject());
        Assert.Null(SnapshotFolders.Restore(swap));
        AssertPreviousOnly();
    }

    [Fact]
    public void Unreadable_or_damaged_project_files_leave_the_previous_copy()
    {
        Assert.Throws<InvalidDataException>(() => Put(Zip(("projet.json", "{ not json"), ("stream/a.ymap", "new"))));
        AssertPreviousOnly();
        Assert.ThrowsAny<Exception>(() => Put(Zip(("stream/a.ymap", "new")))); // No projet.json.
        AssertPreviousOnly();
        Assert.ThrowsAny<Exception>(() => Put(NewProject()[..40]));
        AssertPreviousOnly();
    }

    [Fact]
    public void A_locked_file_in_the_previous_copy_keeps_it_in_place()
    {
        using (File.Open(Path.Combine(Folder, "stream", "a.ymap"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Put(NewProject(), move: (from, to) => Directory.Move(from, to)));
        AssertPreviousOnly();
    }

    [Fact]
    public void A_move_held_by_a_sync_client_falls_back_on_a_complete_copy()
    {
        // Every move of the received folders fails (OneDrive holding them); the previous copy can still be set aside.
        void Held(string from, string to)
        {
            if (Path.GetFileName(from).StartsWith('.'))
                throw new IOException("held");
            Directory.Move(from, to);
        }

        var swap = Put(NewProject(), move: Held);
        Assert.Equal("new", Read("stream/b.ymap"));
        SnapshotFolders.Done(swap);
        Assert.Equal(["Projet"], Directory.EnumerateDirectories(_online).Select(Path.GetFileName));
    }

    [Fact]
    public void An_interrupted_copy_puts_the_previous_copy_back()
    {
        void Held(string from, string to)
        {
            if (Path.GetFileName(from).StartsWith('.'))
                throw new IOException("held");
            Directory.Move(from, to);
        }
        void Interrupted(string from, string to)
        {
            if (to == Folder)
            {
                Write(to, "stream/a.ymap", "half");
                throw new IOException("disk full");
            }
            SnapshotFolders.CopyFolder(from, to);
        }

        Assert.ThrowsAny<IOException>(() => Put(NewProject(), Held, Interrupted));
        AssertPreviousOnly();
    }

    [Fact]
    public void Two_attempts_close_together_do_not_share_their_folders()
    {
        var first = Put(NewProject());
        Write(Folder, "stream/a.ymap", "first");
        var second = Put(NewProject());
        Assert.NotEqual(first.Previous, second.Previous);
        Assert.Equal("first", File.ReadAllText(Path.Combine(second.Previous!, "stream", "a.ymap")));
        SnapshotFolders.Done(second);
        Assert.True(Directory.Exists(first.Previous)); // Its own session's copy, never removed by another.
    }

    [Fact]
    public void A_previous_copy_that_cannot_be_put_back_is_named()
    {
        var swap = Put(NewProject());
        using (File.Open(Path.Combine(Folder, "stream", "b.ymap"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            string? kept = SnapshotFolders.Restore(swap);
            Assert.Contains(swap.Previous!, kept);
        }
        Assert.Equal("previous", File.ReadAllText(Path.Combine(swap.Previous!, "stream", "a.ymap")));
    }
}
