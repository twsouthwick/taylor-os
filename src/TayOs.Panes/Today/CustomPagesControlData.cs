using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Today;

/// <summary>One page in the Pages list, linking to its detail, with its reorder actions.</summary>
public sealed record CustomPagesListRow(string Id, string Glyph, string Title, string Href, PaneStatus? Badge,
    EventCallback MoveUp, EventCallback MoveDown);

/// <summary>The owner's pages in nav order, the selected page and whether another page can be added.</summary>
public sealed record CustomPagesListData(IReadOnlyList<CustomPagesListRow> Rows, string? SelectedId, bool Creating, bool AtLimit,
    bool Busy, string NewHref);

/// <summary>The selected page's heading, its template origin and a link to the page itself.</summary>
public sealed record CustomPageHeaderData(string Glyph, string Title, PaneStatus? Badge, string? TemplateTitle, string OpenHref);

/// <summary>The selected page's Show in menu switch. The last visible page stays in the menu.</summary>
public sealed record CustomPageVisibilityData(string Id, string Title, bool Visible, bool LastVisible, bool Busy, EventCallback Toggle);

public enum CustomPageConfirmation { None, Reset, Delete }

/// <summary>
/// The selected page's Reset to default (only for a template's page) and Delete actions, and the confirmation for the one
/// the owner started. The last visible page can't be deleted.
/// </summary>
public sealed record CustomPageDangerData(string Title, string? TemplateTitle, bool LastVisible, bool Busy,
    CustomPageConfirmation Confirming, EventCallback StartReset, EventCallback StartDelete, EventCallback Confirm, EventCallback Cancel);
