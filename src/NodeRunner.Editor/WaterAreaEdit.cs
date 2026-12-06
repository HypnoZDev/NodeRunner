using NodeRunner.Data.Maps;
using NodeRunner.Data.Water;

namespace NodeRunner.Editor;

// New values for an item of the game's water files (surface, calm zone or zone of waves); null = as in the game.
public sealed class WaterAreaEdit(WaterEdits edits, WaterRef item, WaterArea? before, WaterArea? after, string description) : IEdit
{
    public string Description { get; } = description;
    public MapEntity? Subject => null;
    public WaterRef Item { get; } = item;
    public WaterArea? Before { get; } = before;
    public WaterArea? After { get; } = after;

    public void Redo() => edits.Set(Item, After);

    public void Undo() => edits.Set(Item, Before);
}
