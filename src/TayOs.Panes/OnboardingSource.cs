using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>An optional onboarding contribution from a registered Settings section. Reads only saved owner state.</summary>
public interface IOnboardingSource
{
    IReadOnlyList<ChangeTopic> ChangeTopics { get; }
    Task<OnboardingContribution> ReadOnboardingAsync(ITayOsUser user, IReadOnlyList<IntegrationProviderChoice> providers,
        string returnPath, CancellationToken ct);
}

public sealed record OnboardingContribution(int SourceCount, OnboardingCard? Setup,
    Func<IReadOnlyList<WorkItemProgress>, IEnumerable<OnboardingCard>>? Recovery = null);

public sealed record OnboardingCard(string Id, string Title, string Description, PaneButton Action)
{
    public static OnboardingCard? ForProviders(string id, string title, string description, PaneButton action,
        IEnumerable<IntegrationProviderChoice> providers) =>
        providers.Any(choice => !choice.Provider.RequiresSetup) ? new(id, title, description, action) : null;
}
