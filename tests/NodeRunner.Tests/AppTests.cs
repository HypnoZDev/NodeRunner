using NodeRunner.App.Configuration;
using NodeRunner.App.World;

namespace NodeRunner.Tests;

// The FiveM export puts the new files in place of the previous ones in one go, or not at all.
public class ResourceCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-commit-" + Guid.NewGuid().ToString("N"));
    private readonly string _resource;
    private readonly string _staging;
    private readonly string _backup;

    public ResourceCommitTests()
    {
        _resource = Path.Combine(_root, "my_map");
        _staging = Path.Combine(_root, "staging");
        _backup = Path.Combine(_root, "old");
        Write(_resource, "fxmanifest.lua", "old manifest");
        Write(_resource, "stream/a.ymap", "old a");
        Write(_resource, "stream/b.ymap", "old b");
        Write(_resource, "stream/readme.txt", "user notes");
        Write(_resource, "client.lua", "user script");
        Write(_resource, ResourceExporter.InventoryFileName, "fxmanifest.lua\nstream\\a.ymap\nstream\\b.ymap\n..\\outside.txt");
        Write(_resource, "stream/custom_sign.ydr", "user model");
        Write(_root, "outside.txt", "not ours");
        Write(_staging, "fxmanifest.lua", "new manifest");
        Write(_staging, "stream/a.ymap", "new a");
        Write(_staging, "stream/c.ytyp", "new c");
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

    [Fact]
    public void Commit_ReplacesTheExportedFiles_AndKeepsTheUsersOwn()
    {
        string? error = ResourceExporter.Commit(_staging, _resource, _backup, out bool keepWork, out _);

        Assert.Null(error);
        Assert.False(keepWork);
        Assert.Equal("new manifest", Read("fxmanifest.lua"));
        Assert.Equal("new a", Read("stream/a.ymap"));
        Assert.Equal("new c", Read("stream/c.ytyp"));
        Assert.False(File.Exists(Path.Combine(_resource, "stream", "b.ymap"))); // No longer exported.
        Assert.Equal("user notes", Read("stream/readme.txt"));
        Assert.Equal("user script", Read("client.lua"));
        Assert.Equal("user model", Read("stream/custom_sign.ydr"));
        Assert.True(File.Exists(Path.Combine(_root, "outside.txt")));

        // The next export removes c.ytyp if it no longer writes it, and still keeps the user's model.
        Directory.Delete(_staging, recursive: true);
        Write(_staging, "fxmanifest.lua", "newer manifest");
        Assert.Null(ResourceExporter.Commit(_staging, _resource, _backup + "2", out _, out var kept));
        Assert.False(File.Exists(Path.Combine(_resource, "stream", "c.ytyp")));
        Assert.Equal("user model", Read("stream/custom_sign.ydr"));
        Assert.Empty(kept);
    }

    [Fact]
    public void Commit_OverAnExportWithoutInventory_KeepsAndListsTheFilesItNoLongerWrites()
    {
        File.Delete(Path.Combine(_resource, ResourceExporter.InventoryFileName));

        Assert.Null(ResourceExporter.Commit(_staging, _resource, _backup, out _, out var kept));

        Assert.Equal("new a", Read("stream/a.ymap"));
        Assert.Equal("old b", Read("stream/b.ymap"));
        Assert.Equal(["b.ymap", "custom_sign.ydr"], kept.Order());
        Assert.True(File.Exists(Path.Combine(_resource, ResourceExporter.InventoryFileName)));
    }

    [Fact]
    public void Commit_ThatFailsWhileSettingAsideTheOldFiles_LeavesThePreviousExport()
    {
        // b.ymap is open in another program: it cannot be moved, after a.ymap already was.
        using (File.Open(Path.Combine(_resource, "stream", "b.ymap"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            string? error = ResourceExporter.Commit(_staging, _resource, _backup, out bool keepWork, out _);
            Assert.NotNull(error);
            Assert.False(keepWork);
        }

        AssertPreviousExport();
    }

    [Fact]
    public void Commit_ThatFailsWhilePlacingTheNewFiles_LeavesThePreviousExport()
    {
        // The old files are already set aside and some new ones placed when c.ytyp cannot be moved.
        using (File.Open(Path.Combine(_staging, "stream", "c.ytyp"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            string? error = ResourceExporter.Commit(_staging, _resource, _backup, out bool keepWork, out _);
            Assert.NotNull(error);
            Assert.False(keepWork);
        }

        AssertPreviousExport();
        Assert.False(File.Exists(Path.Combine(_resource, "stream", "c.ytyp")));
    }

    [Fact]
    public void Commit_WhoseRestoreAlsoFails_KeepsTheOriginalsUntilTheNextExportPutsThemBack()
    {
        // The new a.ymap is read-only: once placed it cannot be removed again, so a.ymap cannot be put back.
        string newA = Path.Combine(_staging, "stream", "a.ymap");
        File.SetAttributes(newA, FileAttributes.ReadOnly);
        string work = Path.Combine(_resource, ResourceExporter.WorkFolderName);
        string run = Path.Combine(work, "run1");
        string? error;
        using (File.Open(Path.Combine(_staging, "stream", "c.ytyp"), FileMode.Open, FileAccess.Read, FileShare.None))
            error = ResourceExporter.Commit(_staging, _resource, run, out bool keepWork, out _);

        Assert.NotNull(error);
        Assert.Contains("a.ymap", error);
        Assert.Equal("old a", File.ReadAllText(Path.Combine(run, "old", "stream", "a.ymap")));
        Assert.Equal("old manifest", Read("fxmanifest.lua")); // The others are back already.
        Assert.Equal("old b", Read("stream/b.ymap"));
        Assert.Equal(ResourceExporter.TargetState.Ours, ResourceExporter.Inspect(_resource));

        // The next export first finishes the job, then may start: the originals were not thrown away.
        string placedA = Path.Combine(_resource, "stream", "a.ymap");
        Assert.NotNull(ResourceExporter.RecoverPending(_resource, work)); // Still read-only.
        Assert.True(File.Exists(Path.Combine(run, "old", "stream", "a.ymap")));
        File.SetAttributes(placedA, FileAttributes.Normal);
        Assert.Null(ResourceExporter.RecoverPending(_resource, work));

        AssertPreviousExport();
        Assert.False(Directory.Exists(run));
        Assert.Equal("user model", Read("stream/custom_sign.ydr"));
        Assert.Contains("stream\\b.ymap", File.ReadAllLines(Path.Combine(_resource, ResourceExporter.InventoryFileName)));
    }

    [Fact]
    public void Commit_ThatCannotWriteTheInventory_LeavesThePreviousOne()
    {
        string previous = Read(ResourceExporter.InventoryFileName);
        string staged = Path.Combine(_staging, ResourceExporter.InventoryFileName);
        File.WriteAllText(staged, "");
        using (File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotNull(ResourceExporter.Commit(_staging, _resource, _backup, out _, out _));

        Assert.Equal(previous, Read(ResourceExporter.InventoryFileName));
        AssertPreviousExport();
    }

    [Fact]
    public void RecoverPending_PutsBackTheBackupLeftByAnOlderVersion()
    {
        string work = Path.Combine(_resource, ResourceExporter.WorkFolderName);
        File.Move(Path.Combine(_resource, "stream", "a.ymap"), Path.Combine(Directory.CreateDirectory(Path.Combine(work, "old", "stream")).FullName, "a.ymap"));
        Write(_resource, "fxmanifest.lua", "half placed");
        File.Move(Path.Combine(_resource, "fxmanifest.lua"), Path.Combine(work, "old", "fxmanifest.lua"));
        Write(_resource, "fxmanifest.lua", "new manifest");
        Write(work, "new/my_map/stream/a.ymap", "new a");

        Assert.Null(ResourceExporter.RecoverPending(_resource, work));

        Assert.Equal("old a", Read("stream/a.ymap"));
        Assert.Equal("half placed", Read("fxmanifest.lua"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
    }

    [Fact]
    public void Lock_RefusesASecondExportOfTheSameResource()
    {
        string work = Directory.CreateDirectory(Path.Combine(_resource, ResourceExporter.WorkFolderName)).FullName;
        using (var first = ResourceExporter.Lock(work))
        {
            Assert.NotNull(first);
            Assert.Null(ResourceExporter.Lock(work));
        }
        using var again = ResourceExporter.Lock(work);
        Assert.NotNull(again);
    }

    private void AssertPreviousExport()
    {
        Assert.Equal("old manifest", Read("fxmanifest.lua"));
        Assert.Equal("old a", Read("stream/a.ymap"));
        Assert.Equal("old b", Read("stream/b.ymap"));
        Assert.Equal("user notes", Read("stream/readme.txt"));
        Assert.Equal("user script", Read("client.lua"));
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_resource, relative));

    private static void Write(string folder, string relative, string text)
    {
        string path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}

public class AppSettingsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nr-settings-" + Guid.NewGuid().ToString("N"));

    private string File_ => Path.Combine(_folder, "settings.json");

    public AppSettingsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Settings_AreReadBackAsSaved()
    {
        var settings = new AppSettings { MaxFps = 75, FieldOfView = 70f, InvertMouseY = true };
        settings.Save(File_);

        var read = AppSettings.Load(File_);

        Assert.Equal(75, read.MaxFps);
        Assert.Equal(70f, read.FieldOfView);
        Assert.True(read.InvertMouseY);
    }

    [Fact]
    public void MissingOrDamagedSettings_StartWithTheDefaults()
    {
        var defaults = new AppSettings();
        Assert.Equal(defaults.MaxFps, AppSettings.Load(File_).MaxFps);

        File.WriteAllText(File_, "{ \"MaxFps\": 75, ");
        Assert.Equal(defaults.MaxFps, AppSettings.Load(File_).MaxFps);
    }

    [Fact]
    public void AFirstLaunch_StartsWithTheDefaultsAndMaySave()
    {
        var loaded = AppSettings.Read(File_);

        Assert.Equal(SettingsTrouble.None, loaded.Trouble);
        Assert.True(loaded.CanSave);
        Assert.Null(loaded.Message());
        Assert.Equal(1, loaded.Settings.CloudQuality);
    }

    [Fact]
    public void OlderSettingsWithoutTheNewerFields_AreReadAndTheirCloudQualityIsChosen()
    {
        File.WriteAllText(File_, "{ \"MaxFps\": 75, \"HdrRendering\": true, \"ShadowResolution\": 4096 }");

        var loaded = AppSettings.Read(File_);

        Assert.Equal(SettingsTrouble.None, loaded.Trouble);
        Assert.Equal(75, loaded.Settings.MaxFps);
        Assert.Equal(3, loaded.Settings.CloudQuality);
    }

    [Fact]
    public void ATruncatedFile_IsKeptAsItWasBeforeTheDefaultsReplaceIt()
    {
        const string damaged = "{ \"MaxFps\": 75, \"FieldOf";
        File.WriteAllText(File_, damaged);

        var loaded = AppSettings.Read(File_);

        Assert.Equal(SettingsTrouble.Damaged, loaded.Trouble);
        Assert.True(loaded.CanSave);
        Assert.Equal(AppSettings.DamagedCopy(File_), loaded.Backup);
        Assert.Equal(Path.Combine(_folder, "settings.damaged.json"), loaded.Backup);
        Assert.Equal(damaged, File.ReadAllText(loaded.Backup!));
        Assert.Contains(loaded.Backup!, loaded.Message());
        Assert.Equal(new AppSettings().MaxFps, loaded.Settings.MaxFps);

        // The defaults written next do not touch the copy.
        var state = new NodeRunner.App.AppState(new AppPaths(_folder, Path.Combine(_folder, "data"), false), loaded.Settings) { KeepSettingsFile = !loaded.CanSave };
        state.SaveSettings();
        Assert.Equal(SettingsTrouble.None, AppSettings.Read(File_).Trouble);
        Assert.Equal(damaged, File.ReadAllText(loaded.Backup!));
    }

    [Fact]
    public void AFileThatCannotBeRead_IsNeverWrittenOver()
    {
        var settings = new AppSettings { MaxFps = 75 };
        settings.Save(File_);
        byte[] original = File.ReadAllBytes(File_);

        SettingsLoad loaded;
        using (File.Open(File_, FileMode.Open, FileAccess.Read, FileShare.None))
            loaded = AppSettings.Read(File_);

        Assert.Equal(SettingsTrouble.Unreadable, loaded.Trouble);
        Assert.False(loaded.CanSave);
        Assert.NotNull(loaded.Message());
        var state = new NodeRunner.App.AppState(new AppPaths(_folder, Path.Combine(_folder, "data"), false), loaded.Settings) { KeepSettingsFile = !loaded.CanSave };
        state.SaveSettings();
        Assert.Equal(original, File.ReadAllBytes(File_));
    }

    [Fact]
    public void ADamagedFileThatCannotBeCopied_IsNeverWrittenOver()
    {
        File.WriteAllText(File_, "{ broken");
        // Something in the way of the copy (a folder of that name), as in a folder where nothing can be written.
        Directory.CreateDirectory(AppSettings.DamagedCopy(File_));

        var loaded = AppSettings.Read(File_);

        Assert.Equal(SettingsTrouble.DamagedNotKept, loaded.Trouble);
        Assert.False(loaded.CanSave);
        Assert.Null(loaded.Backup);
        Assert.Equal("{ broken", File.ReadAllText(File_));
    }
}

// GTA V offers everything; the other games are browsed without being changed.
public class GameFeaturesTests
{
    [Fact]
    public void Gta5HasEveryFeature()
    {
        var features = GameFeatures.Of(GameKind.Gta5);
        Assert.True(features.Editing && features.Gta5Exports && features.Online && features.PedViewer && features.CutsceneViewer);
    }

    [Fact]
    public void Gta4IsBrowseOnly()
    {
        var features = GameFeatures.Of(GameKind.Gta4);
        Assert.False(features.Editing || features.Gta5Exports || features.Online || features.PedViewer || features.CutsceneViewer);
    }
}

public class OccluderFileNamesTests
{
    [Fact]
    public void The_project_boxes_are_split_into_files_that_hold_them()
    {
        int max = NodeRunner.Data.Native.Maps.OccluderFile.MaxBoxesPerFile;
        Assert.Equal(["res_occl.ymap"], OccluderEdits.ProjectFileNames("res_occl.ymap", max));
        Assert.Equal(["res_occl.ymap", "res_occl_2.ymap", "res_occl_3.ymap"], OccluderEdits.ProjectFileNames("res_occl.ymap", 2 * max + 1));
    }
}

// A check before export describes the data it was made for: any change since (even one that keeps the number of map
// files) makes its collision and occlusion cuts unusable. Alone: the stamp holds revisions shared by the whole process,
// which other tests change.
[CollectionDefinition(nameof(ExportStampTests), DisableParallelization = true)]
public class ExportStampCollection;

[Collection(nameof(ExportStampTests))]
public class ExportStampTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-stamp-" + Guid.NewGuid().ToString("N"));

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

    private sealed class Change : NodeRunner.Editor.IEdit
    {
        public string Description => "change";
        public NodeRunner.Data.Maps.MapEntity? Subject => null;
        public void Undo() { }
        public void Redo() { }
    }

    [Fact]
    public void Every_edit_undo_redo_and_new_branch_changes_the_stamp()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var state = new NodeRunner.App.AppState(new AppPaths(_root, Path.Combine(_root, "data"), false), new AppSettings());
        var seen = new List<NodeRunner.App.AppState.ExportStamp> { state.CurrentExportStamp };
        Assert.Equal(seen[0], state.CurrentExportStamp); // Nothing changed: the same stamp.

        state.History.Add(new Change());
        seen.Add(state.CurrentExportStamp);
        state.History.Undo();
        seen.Add(state.CurrentExportStamp);
        state.History.Add(new Change()); // Same number of changes as before the undo, another state.
        seen.Add(state.CurrentExportStamp);
        state.History.Undo();
        state.History.Redo();
        seen.Add(state.CurrentExportStamp);

        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void Cuts_are_usable_only_for_the_stamp_and_ground_option_they_were_computed_for()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var state = new NodeRunner.App.AppState(new AppPaths(_root, Path.Combine(_root, "data"), false), new AppSettings());
        var before = new NodeRunner.App.Ui.ExportWindow.CheckKey("folder", "my_map", false, state.CurrentExportStamp);

        // Another name only changes the conflict report, not the cuts.
        Assert.True(NodeRunner.App.Ui.ExportWindow.CutsAreCurrent(before, before with { Name = "other" }));
        Assert.False(NodeRunner.App.Ui.ExportWindow.CutsAreCurrent(before, before with { RemoveGround = true }));

        state.History.Add(new Change());
        var now = before with { Stamp = state.CurrentExportStamp };
        Assert.False(NodeRunner.App.Ui.ExportWindow.CutsAreCurrent(before, now));
    }
}

// What the status bar reads every frame is kept between changes, and follows each one.
public class PendingSaveTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nr-pending-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void TheMapsToSave_FollowEveryChangeUndoAndRedo()
    {
        var state = new NodeRunner.App.AppState(new AppPaths(_folder, Path.Combine(_folder, "data"), false), new AppSettings());
        var a = new NodeRunner.Data.Maps.MapEntity { ArchetypeHash = 1, Position = System.Numerics.Vector3.Zero };
        var b = new NodeRunner.Data.Maps.MapEntity { ArchetypeHash = 2, Position = System.Numerics.Vector3.Zero };
        var first = new NodeRunner.Data.Maps.MapData { NameHash = 10, Entities = [a] };
        var second = new NodeRunner.Data.Maps.MapData { NameHash = 20, Entities = [b] };
        a.Map = first;
        b.Map = second;
        void Move(NodeRunner.Data.Maps.MapEntity entity)
        {
            var before = NodeRunner.Editor.Placement.Of(entity);
            var after = before with { Position = before.Position + System.Numerics.Vector3.UnitX };
            after.ApplyTo(entity);
            state.History.Add(new NodeRunner.Editor.PlacementEdit(entity, before, after, "move"));
        }

        Assert.Empty(state.MapsToSave);
        Move(a);
        var once = state.MapsToSave;
        Assert.Same(once, state.MapsToSave);
        Assert.Equal([first], once);
        Move(b);
        Assert.Equal([first, second], state.MapsToSave);
        Assert.Equal("2 YMAP", state.PendingSaveText);

        // An undone change still names its map (a file saved earlier is put back); forgetting it does not.
        state.History.Undo();
        Assert.Equal([first, second], state.MapsToSave);
        state.History.ClearRedo();
        Assert.Equal([first], state.MapsToSave);
    }
}

public class FrameTimingsTests
{
    [Fact]
    public void TheSummaryGivesEachPartAndTheWholeFrame()
    {
        Environment.SetEnvironmentVariable("NODERUNNER_FRAME_STATS", Path.Combine(Path.GetTempPath(), "nr-frames.txt"));
        var timings = NodeRunner.App.Diagnostics.FrameTimings.FromEnvironment()!;
        Environment.SetEnvironmentVariable("NODERUNNER_FRAME_STATS", null);
        Assert.Null(NodeRunner.App.Diagnostics.FrameTimings.FromEnvironment());

        for (int i = 0; i < 40; i++)
        {
            timings.Begin(null);
            foreach (var phase in Enum.GetValues<NodeRunner.App.Diagnostics.FrameTimings.Phase>())
            {
                if (phase == NodeRunner.App.Diagnostics.FrameTimings.Phase.World)
                    timings.MarkPart(NodeRunner.App.Diagnostics.FrameTimings.Part.Shadows);
                timings.Mark(phase);
            }
            timings.End(new NodeRunner.App.Diagnostics.FrameTimings.Sample(new System.Numerics.Vector3(i, 0, 0), false, 10, 1000, 5, 0, 1 << 20));
        }

        string summary = timings.Summary();
        Assert.Equal(40, timings.Frames);
        Assert.Contains("frames 40", summary);
        foreach (var part in new[] { "Input", "Interface", "World", "Shadows", "(rest)", "Present", "cpu total", "interval", "alloc KB",
                     "camera moving", "garbage collector", "slowest frames", "memory every 10 s" })
            Assert.Contains(part, summary);
    }
}

public class ModelMemoryBudgetTests
{
    private const long Gb = 1L << 30;

    [Fact]
    public void APcWithPlentyOfMemoryKeepsSeventyPercentOfTheCard()
    {
        var pc = new NodeRunner.App.World.ModelMemoryBudget.PcMemory(CommitLimit: 40 * Gb, CommitFree: 30 * Gb, PhysicalTotal: 32 * Gb, PhysicalFree: 24 * Gb);
        Assert.Equal(7 * Gb, NodeRunner.App.World.ModelMemoryBudget.Compute(10 * Gb, 0, 2 * Gb, pc, sharedMemory: false));
    }

    [Fact]
    public void ASmallPcKeepsRoomForWindowsAndTheOtherPrograms()
    {
        // 8 GB of memory and pagefile 4 GB: 12 GB of commit, 5 GB still free while the models take 1 GB.
        var pc = new NodeRunner.App.World.ModelMemoryBudget.PcMemory(12 * Gb, 5 * Gb, 8 * Gb, 2 * Gb);
        long budget = NodeRunner.App.World.ModelMemoryBudget.Compute(8 * Gb, 0, 1 * Gb, pc, sharedMemory: false);
        Assert.Equal(1 * Gb + 5 * Gb - 2 * Gb, budget);
    }

    [Fact]
    public void ABigPcWhoseProgramsReserveMuchStillKeepsManyModels()
    {
        // 32 GB of memory, 34 GB of commit of which the other programs reserve about 25: 6 GB still free with 2.75 GB
        // of models, 18 GB of memory unused.
        var pc = new NodeRunner.App.World.ModelMemoryBudget.PcMemory(34 * Gb, 6 * Gb, 32 * Gb, 18 * Gb);
        long budget = NodeRunner.App.World.ModelMemoryBudget.Compute(11 * Gb, 0, 11 * Gb / 4, pc, sharedMemory: false);
        Assert.Equal(11 * Gb / 4 + 6 * Gb - 34 * Gb * 6 / 100, budget);
        Assert.True(budget > 6 * Gb);
    }

    [Fact]
    public void ASharedGraphicsChipFollowsThePhysicalMemoryLeft()
    {
        var pc = new NodeRunner.App.World.ModelMemoryBudget.PcMemory(16 * Gb, 8 * Gb, 8 * Gb, 2 * Gb);
        long budget = NodeRunner.App.World.ModelMemoryBudget.Compute(4 * Gb, 0, 1 * Gb, pc, sharedMemory: true);
        // Reserve: a fifth of the 8 GB.
        Assert.Equal(1 * Gb + 2 * Gb - 8 * Gb / 5, budget);
    }

    [Fact]
    public void NeverBelowTheMinimumAndTheChosenSizeWins()
    {
        var full = new NodeRunner.App.World.ModelMemoryBudget.PcMemory(12 * Gb, 0, 8 * Gb, 0);
        Assert.Equal(NodeRunner.App.World.ModelMemoryBudget.Minimum, NodeRunner.App.World.ModelMemoryBudget.Compute(8 * Gb, 0, 0, full, true));
        Assert.Equal(3 * Gb, NodeRunner.App.World.ModelMemoryBudget.Compute(8 * Gb, 3 * Gb, 0, full, true));
    }
}
