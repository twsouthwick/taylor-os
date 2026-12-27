using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Providers;

public sealed record ProviderGroupModel(string Title, string? Description, IReadOnlyList<ProviderGroupRow> Rows,
    bool Saving, PaneButton? NextStep, string? Confirmation);

public sealed record ProviderGroupRow(ProviderToggle Toggle, string Description, IReadOnlyList<ProviderToggle> Features);

public sealed record ProviderToggle(string Id, string Name, bool Enabled, EventCallback Change);
