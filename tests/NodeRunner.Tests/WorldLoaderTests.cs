using System.Collections.Concurrent;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Installation;
using NodeRunner.Data.Native.Archives;

namespace NodeRunner.Tests;

// Loads of the map replaced quickly (projects opened one after the other) or stopped by closing, on an empty game folder.
public class WorldLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr_loader_" + Guid.NewGuid().ToString("N"));
    private readonly GameInstallation _game;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public WorldLoaderTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "game"));
        _game = new GameInstallation(Path.Combine(_root, "game"), GameEdition.Legacy, "test");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class NoKeys : IArchiveKeySource
    {
        public ArchiveKeys Load(GameInstallation installation, IProgress<string>? progress) =>
            new(new byte[32], new byte[ArchiveKeys.NgKeyCount * ArchiveKeys.NgKeyLength], new byte[ArchiveKeys.NgTablesLength]);
    }

    // A project's stream folder holding one unreadable map: its name shows in the errors of the load that read it.
    private string Project(string name)
    {
        string stream = Path.Combine(_root, name, "stream");
        Directory.CreateDirectory(stream);
        File.WriteAllText(Path.Combine(stream, name + ".ymap"), "not a map");
        return stream;
    }

    private static void Until(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, Wait));

    [Fact]
    public void OnlyTheLastOfQuickLoadsPublishesAndClosingWaitsForItsReaders()
    {
        var steps = new ConcurrentQueue<(int Generation, string Step)>();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int heldGeneration = 1;
        var loader = new WorldLoader
        {
            KeySource = () => new NoKeys(),
            StepReached = (generation, step) =>
            {
                steps.Enqueue((generation, step));
                if (generation == Volatile.Read(ref heldGeneration) && step == WorldLoader.MapsStep)
                {
                    held.Set();
                    release.Wait(Wait);
                }
            },
        };
        var selection = new MapSelection(MapVersion.Multiplayer);

        // A, held as it starts reading its maps; then B and C, as when projects are opened one after the other.
        loader.Load(_game, selection, null, Project("a"));
        Assert.True(held.Wait(Wait));
        var files = loader.Files!;
        loader.RequestMapReload();
        loader.Load(_game, selection, null, Project("b"));
        loader.RequestMapReload();
        loader.Load(_game, selection, null, Project("c"));
        Until(() => !loader.IsBusy);
        release.Set();

        Assert.Equal(3, loader.PublishedGeneration);
        Assert.Null(loader.Error);
        Assert.Equal(selection, loader.Selection);
        Assert.Same(files, loader.Files);
        var errors = loader.Maps!.SavedMapErrors;
        Assert.Contains(errors, e => e.StartsWith("c.ymap"));
        Assert.DoesNotContain(errors, e => e.StartsWith("a.ymap") || e.StartsWith("b.ymap"));

        // D held on the same archives, then the loader closes: they stay open until D has stopped.
        held.Reset();
        release.Reset();
        Volatile.Write(ref heldGeneration, 4);
        loader.RequestMapReload();
        loader.Load(_game, selection, null, Project("d"));
        Assert.True(held.Wait(Wait));
        loader.Dispose();
        Assert.NotNull(files.Installation);
        release.Set();
        Until(() => files.Installation is null);
        Assert.Equal(3, loader.PublishedGeneration);

        // The replaced load A stopped right where it was held: nothing after it.
        Assert.Equal(WorldLoader.MapsStep, steps.Last(s => s.Generation == 1).Step);
        Assert.Equal(WorldLoader.MapsStep, steps.Last(s => s.Generation == 4).Step);
    }
}
