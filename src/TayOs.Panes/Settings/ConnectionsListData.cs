using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Settings;

public sealed record ConnectionsListData(IReadOnlyList<ConnectionsListGroup> Groups, IReadOnlyList<ConnectionsAttentionItem> Attention,
    (string GroupId, ConnectionSelection Selection)? Selected);

/// <summary>A group's rows, or null while they load.</summary>
public sealed record ConnectionsListGroup(string Id, string Title, string Icon, ConnectionGroupRows? Rows, bool Failed,
    string? AddHref, string? AddLabel, string? SettingsHref, string? SettingsLabel, EventCallback Retry)
{
    public Func<string, string?> RowHref { get; init; } = _ => null;
    public IReadOnlyList<ConnectionsServiceItem> Services { get; init; } = [];
}

public sealed record ConnectionsServiceItem(ConnectionRow Row, string? Href);
public sealed record ConnectionsAttentionItem(string GroupId, string GroupTitle, ConnectionRow Row, string? Href, ConnectionDetailKind Kind);

public sealed record ConnectionAddChoice(string Id, string Icon, string Title, string? Description, string Href);

public sealed record ConnectionDetailHeaderData(string GroupTitle, string Title, string? Subtitle, ConnectionAttention? Attention);
