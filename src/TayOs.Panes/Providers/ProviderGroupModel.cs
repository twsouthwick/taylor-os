using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Providers;

public sealed record ProviderGroupModel(string Title, string? Description, IReadOnlyList<ProviderGroupRow> Rows,
    bool Saving, PaneButton? NextStep, string? Confirmation)
{
    public string? Anchor { get; init; }

    /// <summary>Settings sections nested in this group, where the owner configures its providers.</summary>
    public IReadOnlyList<ProviderGroupLink> Links { get; init; } = [];
}

public sealed record ProviderGroupLink(string Id, string Title, string Icon, string Summary, string Href);

/// <summary>A registered provider and the choices it contributes for configuring it.</summary>
public sealed record ProviderGroupRow(string Id, string Name, string Description, IReadOnlyList<ProviderToggle> Features)
{
    /// <summary>
    /// Sets up or removes a provider that has nothing of its own to configure. Null for providers that are set up by
    /// configuring their accounts, sources or places in the group's sections.
    /// </summary>
    public PaneButton? Setup { get; init; }
    public PaneButton? Configure { get; init; }
    public string? SetupNotice { get; init; }

    public bool SetUp { get; init; }
}

public sealed record ProviderToggle(string Id, string Name, bool Enabled, EventCallback Change)
{
    public bool ResumeRequired { get; init; }
}
