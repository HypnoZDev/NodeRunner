using NodeRunner.Data.Maps;
using NodeRunner.Data.Trains;

namespace NodeRunner.Editor;

// New settings and points for a game train track; null = as in the game.
public sealed class TrainTrackEdit(TrainEdits edits, int track, TrainTrackState? before, TrainTrackState? after, string description) : IEdit
{
    public string Description { get; } = description;
    public MapEntity? Subject => null;
    public int Track { get; } = track;
    public TrainTrackState? Before { get; } = before;
    public TrainTrackState? After { get; } = after;

    public void Redo() => edits.Set(Track, After);

    public void Undo() => edits.Set(Track, Before);
}
