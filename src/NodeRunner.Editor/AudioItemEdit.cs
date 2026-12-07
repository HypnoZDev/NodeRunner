using NodeRunner.Data.Audio;
using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// An ambient zone or a static emitter of the audio game data changed, added or deleted.
public sealed class AudioItemEdit(AudioEdits edits, AudioItemRef item, AudioState before, AudioState after, string description) : IEdit
{
    public string Description { get; } = description;
    public MapEntity? Subject => null;
    public AudioItemRef Item { get; } = item;
    public AudioState Before { get; } = before;
    public AudioState After { get; } = after;

    public void Redo() => edits.Set(Item, After);

    public void Undo() => edits.Set(Item, Before);
}
