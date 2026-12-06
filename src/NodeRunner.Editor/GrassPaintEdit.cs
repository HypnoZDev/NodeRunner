using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// What a stroke of the grass brush changed in one grass file: tufts painted, painted tufts wiped away (kept whole, to
// be put back by Undo) and tufts of the game's file taken away.
public sealed record GrassFileChange(string File, IReadOnlyList<GrassTuft> Added, IReadOnlyList<GrassTuft> Erased, IReadOnlyList<long> ErasedOriginals)
{
    public int Count => Added.Count + Erased.Count + ErasedOriginals.Count;
}

// A stroke of the grass brush (painting or erasing), undone as one step.
public sealed class GrassPaintEdit(GrassEdits edits, string description, IReadOnlyList<GrassKind> kinds, IReadOnlyList<GrassFileChange> changes) : IEdit
{
    public string Description { get; } = description;
    public MapEntity? Subject => null;
    public IReadOnlyList<GrassKind> Kinds { get; } = kinds;
    public IReadOnlyList<GrassFileChange> Changes { get; } = changes;

    public void Redo()
    {
        foreach (var kind in Kinds)
            edits.SetKind(kind);
        foreach (var change in Changes)
        {
            if (change.Added.Count > 0)
                edits.Add(change.File, change.Added);
            if (change.Erased.Count > 0)
                edits.RemoveAdded(change.File, change.Erased.Select(t => t.Id));
            if (change.ErasedOriginals.Count > 0)
                edits.RemoveOriginals(change.File, change.ErasedOriginals);
        }
    }

    public void Undo()
    {
        foreach (var change in Changes)
        {
            if (change.Added.Count > 0)
                edits.RemoveAdded(change.File, change.Added.Select(t => t.Id));
            if (change.Erased.Count > 0)
                edits.Add(change.File, change.Erased);
            if (change.ErasedOriginals.Count > 0)
                edits.RestoreOriginals(change.File, change.ErasedOriginals);
        }
    }
}
