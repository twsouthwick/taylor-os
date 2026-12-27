using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Providers;

public sealed record ProviderGroupModel(string Title, string? Description, IReadOnlyList<ProviderGroupRow> Rows,
    bool Saving, PaneButton? NextStep, string? Confirmation)
{
    public string? Anchor { get; init; }

    /// <summary>Settings sections nested in this group, shown whether or not its providers are on.</summary>
    public IReadOnlyList<ProviderGroupLink> Links { get; init; } = [];
}

public sealed record ProviderGroupLink(string Id, string Title, string Icon, string Summary, string Href);

public sealed record ProviderGroupRow(ProviderToggle Toggle, string Description, IReadOnlyList<ProviderToggle> Features);

public sealed record ProviderToggle(string Id, string Name, bool Enabled, EventCallback Change);
