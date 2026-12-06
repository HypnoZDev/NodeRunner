using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class GrassEditsTests
{
    private const string File = "test_grass_01";
    private static readonly GrassKind Kind = new(0x1234, new Vector3(0.5f, 1.5f, 0.2f), 80f, 40f, 0.6f, 1f);

    // One game batch of 3 tufts in a 10 m box.
    private static GrassBatch Original()
    {
        var instances = new byte[3 * GrassBatch.InstanceSize];
        for (int i = 0; i < 3; i++)
        {
            ushort f = (ushort)(i * 30000);
            BitConverter.TryWriteBytes(instances.AsSpan(i * 16), f);
            BitConverter.TryWriteBytes(instances.AsSpan(i * 16 + 2), f);
            instances[i * 16 + 11] = 128;
        }
        return new GrassBatch
        {
            ArchetypeHash = Kind.Archetype, Min = Vector3.Zero, Max = new Vector3(10f), ScaleRange = Kind.ScaleRange,
            LodDistance = Kind.LodDistance, FadeStart = Kind.FadeStart, InstanceFadeRange = Kind.InstanceFadeRange,
            OrientToTerrain = Kind.OrientToTerrain, Instances = instances,
        };
    }

    private static GrassTuft Tuft(Vector3 at) => new(GrassEdits.NewId(), Kind.Archetype, at, 128, 128, 90, 110, 50, 200);

    [Fact]
    public void Apply_takes_away_erased_tufts_and_adds_painted_ones()
    {
        var edits = new GrassEdits();
        edits.SetKind(Kind);
        edits.RemoveOriginals(File, [GrassEdits.Ref(0, 1)]);
        var painted = new[] { Tuft(new Vector3(1, 1, 0)), Tuft(new Vector3(2, 1, 0)), Tuft(new Vector3(100, 100, 5)) };
        edits.Add(File, painted);

        var batches = edits.Apply(File, [Original()]);

        Assert.Equal(2, batches[0].Count);
        Assert.Equal(new Vector3(9.155f, 9.155f, 0f), batches[0].Position(1), new Vector3Comparer(0.01f));
        // Two cells of 32 m: two batches of painted tufts, every tuft where it was painted.
        Assert.Equal(3, batches.Count);
        var positions = batches.Skip(1).SelectMany(b => Enumerable.Range(0, b.Count).Select(b.Position)).ToList();
        foreach (var tuft in painted)
            Assert.Contains(positions, p => Vector3.Distance(p, tuft.Position) < 0.01f);
        Assert.All(batches.Skip(1), b => Assert.Equal(Kind.LodDistance, b.LodDistance));

        // Undone by hand: the game file again.
        edits.RestoreOriginals(File, [GrassEdits.Ref(0, 1)]);
        edits.RemoveAdded(File, painted.Select(t => t.Id));
        Assert.True(edits.IsEmpty);
        Assert.Equal(3, edits.Apply(File, [Original()])[0].Count);
    }

    [Fact]
    public void Json_keeps_every_change()
    {
        var edits = new GrassEdits();
        edits.SetKind(Kind);
        edits.RemoveOriginals(File, [GrassEdits.Ref(0, 2)]);
        var tuft = Tuft(new Vector3(3, 4, 5));
        edits.Add(GrassEdits.ProjectFile, [tuft]);

        var back = GrassEdits.FromJson(edits.ToJson());

        Assert.Equal(Kind, back.Kinds[Kind.Archetype]);
        Assert.True(back.IsRemoved(File, GrassEdits.Ref(0, 2)));
        Assert.Equal(tuft, Assert.Single(back.AddedIn(GrassEdits.ProjectFile)));
    }

    [Fact]
    public void A_stroke_is_shared_in_an_online_session_and_undone()
    {
        var mine = new GrassEdits();
        var tuft = Tuft(new Vector3(1, 2, 3));
        mine.SetKind(Kind);
        mine.Add(File, [tuft]);
        mine.RemoveOriginals(File, [GrassEdits.Ref(0, 0)]);
        var edit = new GrassPaintEdit(mine, "herbe", [Kind], [new GrassFileChange(File, [tuft], [], [GrassEdits.Ref(0, 0)])]);

        var codecs = EditCodecs.ForEditor();
        var library = new MapLibrary();
        var message = codecs.Encode(edit, library);
        var theirs = new GrassEdits();
        var received = codecs.Apply(message, new EditContext { Library = library, Grass = theirs });

        Assert.Equal(tuft, Assert.Single(theirs.AddedIn(File)));
        Assert.True(theirs.IsRemoved(File, GrassEdits.Ref(0, 0)));
        received.Undo();
        Assert.True(theirs.IsEmpty);
    }

    private sealed class Vector3Comparer(float tolerance) : IEqualityComparer<Vector3>
    {
        public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) <= tolerance;
        public int GetHashCode(Vector3 v) => 0;
    }
}
