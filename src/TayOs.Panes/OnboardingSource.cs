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

public sealed record OnboardingCard(string Id, string Title, string Description, PaneButton? Action,
    IReadOnlyList<IntegrationProvider> OptIns, string? OptInHelp = null)
{
    public static OnboardingCard? ForProviders(string id, string title, string description, PaneButton action,
        IEnumerable<IntegrationProviderChoice> providers, string optInHelp)
    {
        var choices = providers.ToArray();
        if (choices.Length == 0)
            return null;
        if (choices.Any(choice => choice.Enabled))
            return new(id, title, description, action, []);
        return new(id, title, description, null, [.. choices.Select(choice => choice.Provider)], optInHelp);
    }
}
