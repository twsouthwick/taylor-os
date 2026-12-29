using TayOs.Components.Panes;

namespace TayOs.Components;

public sealed class DashboardTab
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public PaneGroup Group { get; init; }
    public string? TabGroup { get; init; }
    public bool ShowsWorkQueue { get; init; }

    /// <summary>
    /// For an owner's entry, such as a saved page, the destination it opens; its content comes from that destination's
    /// pane. Null for a registered pane, which opens at its landing destination.
    /// </summary>
    public PaneDestination? Destination { get; init; }

    /// <summary>Whether navigation lists the tab. An unlisted entry still names its destination when it's open.</summary>
    public bool InNavigation { get; init; } = true;

    /// <summary>Whether the pane's content is recreated for each item it opens rather than kept across items.</summary>
    public bool KeysContentByItem { get; init; }
    public required PaneControlPage ControlPage { get; init; }
}
