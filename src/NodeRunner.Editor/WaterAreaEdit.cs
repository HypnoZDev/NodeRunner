using NodeRunner.Data.Maps;
using NodeRunner.Data.Water;

namespace NodeRunner.Editor;

// An item of the water files changed, added or deleted (surface, calm zone or zone of waves).
public sealed class WaterAreaEdit(WaterEdits edits, WaterRef item, WaterState before, WaterState after, string description) : IEdit
{
    public string Description { get; } = description;
    public MapEntity? Subject => null;
    public WaterRef Item { get; } = item;
    public WaterState Before { get; } = before;
    public WaterState After { get; } = after;

    public void Redo() => edits.Set(Item, After);

    public void Undo() => edits.Set(Item, Before);
}
