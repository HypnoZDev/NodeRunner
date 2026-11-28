using NodeRunner.App.Configuration;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

// The export as the window and the live link run it, without the window: from the project to the resource on disk.
public sealed class ProjectExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nr-project-export-" + Guid.NewGuid().ToString("N"));
    private static readonly HashSet<string> None = new(StringComparer.OrdinalIgnoreCase);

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

    private NodeRunner.App.AppState StateWithProject(out string stream)
    {
        string data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        var project = MapProject.Create(Path.Combine(_root, "project"), "project", MapVersion.Multiplayer, null);
        stream = project.StreamFolder;
        Directory.CreateDirectory(stream);
        File.WriteAllBytes(Path.Combine(stream, "own_prop.ydr"), [1, 2, 3, 4]);
        var state = new NodeRunner.App.AppState(new AppPaths(_root, data, false), new AppSettings { ProjectFolder = project.Folder });
        state.RestoreProject();
        Assert.NotNull(state.Project);
        return state;
    }

    private static ProjectExport.Request Request(string target, ExportChecker.Result? check = null, bool current = false) =>
        new(target, Path.GetFileName(target), Solo: false, check, current, None, None);

    [Fact]
    public void TheProjectFilesBecomeAResourceAndTheWindowGetsItsText()
    {
        var state = StateWithProject(out _);
        string target = Path.Combine(_root, "resources", "my_map");

        var outcome = ProjectExport.Run(state, Request(target));

        Assert.True(outcome.Success, outcome.Text);
        Assert.False(outcome.Refused);
        Assert.Equal(target, outcome.Folder);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Path.Combine(target, "stream", "own_prop.ydr")));
        Assert.Contains("own_prop.ydr", File.ReadAllText(Path.Combine(target, ResourceExporter.InventoryFileName)));
        Assert.True(File.Exists(Path.Combine(target, FiveMResource.ManifestFileName)));
        Assert.Contains("1 fichier(s) du projet", outcome.Summary);
        Assert.Contains(target, outcome.Text);
        Assert.False(Directory.Exists(Path.Combine(target, ResourceExporter.WorkFolderName)));
    }

    [Fact]
    public void AFolderNodeRunnerDidNotMakeIsLeftAlone()
    {
        var state = StateWithProject(out _);
        string target = Directory.CreateDirectory(Path.Combine(_root, "resources", "someone_else")).FullName;
        File.WriteAllText(Path.Combine(target, "fxmanifest.lua"), "theirs");

        var outcome = ProjectExport.Run(state, Request(target));

        Assert.False(outcome.Success);
        Assert.False(outcome.Refused);
        Assert.Null(outcome.Folder); // Nothing written: no folder to open.
        Assert.StartsWith("Échec de l'export", outcome.Text);
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(target, "fxmanifest.lua")));
        Assert.Single(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public void ModifiedMapsAreNotExportedWithoutACheckOfTheProjectAsItIsNow()
    {
        var state = StateWithProject(out _);
        var entity = new MapEntity { ArchetypeHash = 1, Position = System.Numerics.Vector3.Zero };
        var map = new MapData { NameHash = 10, Entities = [entity] };
        entity.Map = map;
        var before = Placement.Of(entity);
        var after = before with { Position = before.Position + System.Numerics.Vector3.UnitX };
        after.ApplyTo(entity);
        state.History.Add(new PlacementEdit(entity, before, after, "move"));
        Assert.Equal([map], state.MapsToExport);
        string target = Path.Combine(_root, "resources", "my_map");
        var check = new ExportChecker.Result([], "", [], []);

        foreach (var request in new[] { Request(target), Request(target, check, current: false) })
        {
            var outcome = ProjectExport.Run(state, request);
            Assert.False(outcome.Success);
            Assert.True(outcome.Refused);
            Assert.False(Directory.Exists(target));
        }
    }

    [Fact]
    public void UntickedFilesAreLeftOutOfTheCuts()
    {
        OccluderFileCut Cut(string name) => new(@"x64\levels\" + name, new HashSet<int> { 1 }, new Dictionary<int, IReadOnlySet<int>>(), []);
        var check = new ExportChecker.Result([], "", [], [Cut("a_occl_01.ymap"), Cut("b_occl_02.ymap")]);
        var unticked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "A_OCCL_01.YMAP" };

        Assert.Equal(["b_occl_02.ymap"], ProjectExport.SelectedOcclusionCuts(check, unticked).Select(c => c.FileName));
        Assert.Equal(2, ProjectExport.SelectedOcclusionCuts(check, None).Count);
        Assert.Empty(ProjectExport.SelectedOcclusionCuts(null, None));
        Assert.Empty(ProjectExport.SelectedCuts(null, None));
    }
}
