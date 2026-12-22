namespace TayOs.Components.Panes.Layout;

public sealed record PaneTreeNode(string Key, string Label)
{
    public int? Count { get; init; }
    public bool Checkable { get; init; }
    public bool LockedChecked { get; init; }
    public string? DisabledReason { get; init; }
    public IReadOnlyList<PaneTreeNode>? Children { get; init; }
    public bool HasUnloadedChildren { get; init; }
}

public sealed record PaneTreeCheckChange(string Key, bool Checked);
