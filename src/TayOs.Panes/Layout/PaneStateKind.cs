namespace TayOs.Components.Panes.Layout;

/// <summary>What a <see cref="PaneState"/> message reports; it selects the ARIA role and styling.</summary>
public enum PaneStateKind
{
    /// <summary>Nothing to show yet; no live region.</summary>
    Empty,

    /// <summary>Data is loading; announced politely.</summary>
    Loading,

    /// <summary>A non-blocking update, such as a reconnect hint; announced politely.</summary>
    Notice,

    /// <summary>Something failed; announced immediately.</summary>
    Error,
}
