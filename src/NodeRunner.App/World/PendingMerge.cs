using NodeRunner.Editor;

namespace NodeRunner.App.World;

// Changes of another version of a map file, planned but not applied yet: its conflicts wait for a choice.
public sealed record PendingMerge(string OtherFile, string Owner, MergePlan Plan, int Version)
{
    public string FileName => Path.GetFileName(OtherFile);

    public IEnumerable<MergeConflict> Choosable => Plan.Conflicts.Where(c => c.CanChoose);
}
