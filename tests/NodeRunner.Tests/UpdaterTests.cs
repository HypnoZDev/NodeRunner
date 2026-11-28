using System.IO.Compression;
using NodeRunner.App;

namespace NodeRunner.Tests;

public class UpdaterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-update-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _told = [];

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

    private string Folder(string name, params (string Path, string Text)[] files)
    {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        foreach (var (path, text) in files)
        {
            string file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return folder;
    }

    private string Zip(params (string Path, string Text)[] files)
    {
        string source = Folder("source-" + Guid.NewGuid().ToString("N"), files);
        File.Copy(typeof(Program).Assembly.Location, Path.Combine(source, "NodeRunner.dll"));
        string zip = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        ZipFile.CreateFromDirectory(source, zip);
        return zip;
    }

    private string App() => Folder("app", ("NodeRunner.exe", "old exe"), ("NodeRunner.dll", "old dll"), ("lib/a.dll", "old a"),
        ("settings.json", "mine"), ("imgui.ini", "mine"), ("data/strings.txt", "mine"));

    private string NewVersion() => Zip(("NodeRunner.exe", "new exe"), ("lib/a.dll", "new a"), ("lib/b.dll", "new b"),
        ("settings.json", "theirs"), ("data/strings.txt", "theirs"), ("data/added.txt", "added"));

    private Updater.StartAction Recover(string app, bool answer = true) =>
        Updater.Recover(app, _ => answer, text => _told.Add(text));

    private static string Read(string app, string relative) => File.ReadAllText(Path.Combine(app, relative));

    private static void AssertPrevious(string app)
    {
        Assert.Equal("old exe", Read(app, "NodeRunner.exe"));
        Assert.Equal("old dll", Read(app, "NodeRunner.dll"));
        Assert.Equal("old a", Read(app, "lib/a.dll"));
        Assert.False(File.Exists(Path.Combine(app, "lib", "b.dll")));
        Assert.False(File.Exists(Path.Combine(app, "data", "added.txt")));
        AssertUsersFiles(app);
    }

    private static void AssertNew(string app)
    {
        Assert.Equal("new exe", Read(app, "NodeRunner.exe"));
        Assert.Equal("new b", Read(app, "lib/b.dll"));
        Assert.Equal("added", Read(app, "data/added.txt"));
        AssertUsersFiles(app);
    }

    private static void AssertUsersFiles(string app)
    {
        Assert.Equal("mine", Read(app, "settings.json"));
        Assert.Equal("mine", Read(app, "imgui.ini"));
        Assert.Equal("mine", Read(app, "data/strings.txt"));
    }

    private static string Work(string app) => Path.Combine(app, Updater.WorkFolderName);

    [Fact]
    public void AnUpdateReplacesTheProgramKeepsTheUsersFilesAndThePreviousOnesUntilItHasStarted()
    {
        string app = App();
        Updater.Install(NewVersion(), app, Program.Version);

        AssertNew(app);
        Assert.Equal("old exe", Read(app, Path.Combine(Updater.WorkFolderName, "old", "NodeRunner.exe")));

        // First start of the new version: kept until its window opens.
        Assert.Equal(Updater.StartAction.Continue, Recover(app));
        Assert.Equal(Updater.Stage.Started, Updater.PendingStage(app));
        Updater.Confirm(app);
        Assert.False(Directory.Exists(Work(app)));
        AssertNew(app);
        Assert.Empty(_told);
    }

    [Fact]
    public void A_stop_between_any_two_moves_brings_the_previous_version_back_at_the_next_start()
    {
        // 3 files moved away + 5 put in place: every stopping point.
        for (int stop = 1; stop <= 8; stop++)
        {
            string app = App();
            Updater.Install(NewVersion(), app, Program.Version, stopAfterMoves: stop);
            Assert.Equal(Updater.Stage.Installing, Updater.PendingStage(app));

            Assert.Equal(Updater.StartAction.Restart, Recover(app));
            AssertPrevious(app);
            Assert.False(Directory.Exists(Work(app)));
            Directory.Delete(app, recursive: true);
        }
    }

    [Fact]
    public void A_new_version_that_never_opened_its_window_can_be_taken_back()
    {
        string app = App();
        Updater.Install(NewVersion(), app, Program.Version);
        Recover(app); // Started, then closed before its window opened.

        Assert.Equal(Updater.StartAction.Restart, Recover(app, answer: true));
        AssertPrevious(app);

        Updater.Install(NewVersion(), app, Program.Version);
        Recover(app);
        Assert.Equal(Updater.StartAction.Continue, Recover(app, answer: false)); // Kept.
        AssertNew(app);
        Assert.False(Directory.Exists(Work(app)));
    }

    [Fact]
    public void A_file_that_cannot_be_replaced_leaves_the_current_version()
    {
        string app = App();
        using (File.Open(Path.Combine(app, "lib", "a.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => Updater.Install(NewVersion(), app, Program.Version));

        AssertPrevious(app);
        Assert.Null(Updater.PendingStage(app));
        Updater.Install(NewVersion(), app, Program.Version); // Once the file is free.
        AssertNew(app);
    }

    [Fact]
    public void A_file_that_cannot_be_put_back_is_named_with_its_copy_and_retried_at_the_next_start()
    {
        string app = App();
        Updater.Install(NewVersion(), app, Program.Version, stopAfterMoves: 6);
        string stuck = Path.Combine(app, "lib", "a.dll"); // New version in place by then.
        Assert.Equal("new a", File.ReadAllText(stuck));

        using (File.Open(stuck, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(Updater.StartAction.Continue, Recover(app));
        Assert.Contains(stuck, _told[^1]);
        Assert.Contains(Path.Combine(Updater.WorkFolderName, "old", "lib", "a.dll"), _told[^1]);
        Assert.Equal(Updater.Stage.Installing, Updater.PendingStage(app));

        Assert.Equal(Updater.StartAction.Restart, Recover(app));
        AssertPrevious(app);
    }

    [Fact]
    public void An_unfinished_update_or_another_one_in_progress_blocks_a_new_install()
    {
        string app = App();
        Updater.Install(NewVersion(), app, Program.Version, stopAfterMoves: 2);
        Assert.Throws<IOException>(() => Updater.Install(NewVersion(), app, Program.Version));
        Recover(app);

        Directory.CreateDirectory(Work(app));
        using (File.Open(Path.Combine(Work(app), "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => Updater.Install(NewVersion(), app, Program.Version));
        AssertPrevious(app);
    }

    [Fact]
    public void A_prepared_update_touches_nothing_until_applied_and_a_refused_closing_leaves_it_waiting()
    {
        string app = App();
        using (var update = Updater.Prepare(NewVersion(), app, Program.Version))
        {
            AssertPrevious(app);
            // Another copy starting meanwhile neither removes it nor prepares a second one.
            Assert.Equal(Updater.StartAction.Continue, Recover(app));
            Assert.Throws<IOException>(() => Updater.Prepare(NewVersion(), app, Program.Version));
            Assert.True(File.Exists(Path.Combine(Work(app), "new", "NodeRunner.exe")));

            update.Apply(); // Once NodeRunner has closed.
            AssertNew(app);
        }

        string other = Folder("app2", ("NodeRunner.exe", "old exe"));
        using (Updater.Prepare(NewVersion(), other, Program.Version))
        {
        }
        // Given up: the prepared files go, the installation is as it was.
        Assert.Equal("old exe", Read(other, "NodeRunner.exe"));
        Assert.False(Directory.Exists(Path.Combine(Work(other), "new")));
        Updater.Install(NewVersion(), other, Program.Version);
        Assert.Equal("new exe", Read(other, "NodeRunner.exe"));
    }

    [Fact]
    public void The_restarted_copy_waits_only_for_a_real_previous_process()
    {
        Updater.WaitForPrevious([]);
        Updater.WaitForPrevious([Updater.AfterArgument, "abc"]);
        Updater.WaitForPrevious([Updater.AfterArgument, int.MaxValue.ToString()]); // Already ended.
    }

    [Fact]
    public void AnArchiveOfAnotherVersionOrFromElsewhereIsRefused()
    {
        string app = App();
        Assert.Throws<InvalidDataException>(() => Updater.Install(NewVersion(), app, "99.0.0"));
        Assert.Throws<InvalidDataException>(() => Updater.Install(Zip(("lib/a.dll", "x")), app, Program.Version));
        AssertPrevious(app);
        Assert.False(Directory.Exists(Path.Combine(Work(app), "new", "lib")));

        Assert.False(Updater.IsTrustedUrl("https://example.com/NodeRunner-9.9.9-win-x64.zip"));
        Assert.False(Updater.IsTrustedUrl("https://github.com/HypnoZDev/NodeRunner/releases/download/../../x.zip"));
        Assert.True(Updater.IsTrustedUrl("https://github.com/HypnoZDev/NodeRunner/releases/download/v1.6.6/NodeRunner-1.6.6-win-x64.zip"));
    }

    [Fact]
    public void The_list_left_by_the_previous_updater_only_removes_old_files_of_the_installation()
    {
        string app = App();
        string outside = Folder("app-other", ("NodeRunner.exe.old", "x"));
        File.WriteAllText(Path.Combine(app, "lib", "a.dll.old"), "x");
        File.WriteAllLines(Path.Combine(app, "update-cleanup.txt"),
            [Path.Combine(app, "lib", "a.dll.old"), Path.Combine(outside, "NodeRunner.exe.old"), "lib/a.dll", Path.Combine(app, "lib", "a.dll")]);

        Recover(app);

        Assert.False(File.Exists(Path.Combine(app, "lib", "a.dll.old")));
        Assert.True(File.Exists(Path.Combine(outside, "NodeRunner.exe.old"))); // "app-other" starts like "app".
        Assert.Equal("old a", Read(app, "lib/a.dll"));
    }
}
