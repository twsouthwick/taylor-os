using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.News;

public sealed class NewsSourcesSection : SettingsSectionView<NewsSourcesSettingsTab>, IOnboardingSource
{
    internal const string SectionId = "news";
    /// <summary>News sources in Connections, with its lists and publishers.</summary>
    internal static PaneDestination Destination { get; } = ConnectionRoutes.Group(SectionId);
    internal static PaneDestination AddDestination { get; } = ConnectionRoutes.Add(SectionId);
    internal static string Href => ConnectionRoutes.Href(Destination);

    private static PaneButton FollowFeed { get; } = new("Follow a feed", default)
        { Href = ConnectionRoutes.Href(AddDestination), SameTab = true };

    public override string Id => SectionId;
    public override string Title => "News sources";
    public override string ConnectionGroup => SectionId;
    public override string Summary => "Manage followed feeds and publisher sign-ins";
    public override string Icon => "▤";
    public override UserFeatureRequirement ConfiguredWhen { get; } =
        UserFeatureRequirement.Any<IFeedSource>(NewsPaneView.RefreshFeedsAsync);

    public override IEnumerable<PaneControl> SetupActions => [new PaneButtonControl("follow-feed", PaneRegion.Main, FollowFeed)];

    IReadOnlyList<ChangeTopic> IOnboardingSource.ChangeTopics => [ChangeTopic.FeedSources];

    public async Task<OnboardingContribution> ReadOnboardingAsync(ITayOsUser user, IReadOnlyList<IntegrationProviderChoice> providers,
        string returnPath, CancellationToken ct)
    {
        var feeds = await user.ReadFeedsAsync(ct);
        return new(feeds.Count, OnboardingCard.ForProviders("follow-feed", "Follow a news feed",
            "Keep up with updates from a site you trust. No account connection needed.",
            FollowFeed,
            providers.Where(choice => choice.Provider.SetupCapabilities.Contains(typeof(IFeedEntriesFeature)))));
    }
}
