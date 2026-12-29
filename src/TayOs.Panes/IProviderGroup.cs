using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>Settings presentation supplied by the owner of a provider goal. The first matching group wins.</summary>
public interface IProviderGroup
{
    string Id { get; }
    string Title { get; }
    string Description { get; }
    bool Claims(IntegrationProvider provider);
    bool ManagesSetup(IntegrationProvider provider) => false;
    PaneButton? Configure(IntegrationProvider provider) => null;
    string? SetupNotice(IntegrationProvider provider) => null;
    PaneButton? NextStep => null;
}
