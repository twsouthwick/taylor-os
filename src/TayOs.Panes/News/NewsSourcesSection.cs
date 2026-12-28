using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.News;

public sealed class NewsSourcesSection : SettingsSectionView<NewsSourcesSettingsTab>, IOnboardingSource
{
    internal const string SectionId = "news";
    internal const string Href = "./" + SettingsPaneView.PaneId + "/" + SectionId;

    public sealed class Group : IProviderGroup
    {
        public string Id => SectionId;
        public string Title => "News";
        public string Description => "Keep up with updates from sites you choose to follow.";
        public bool Claims(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IFeedEntriesFeature) || capability == typeof(IFeedListFeature));
        public PaneButton NextStep => FollowFeed;
        public PaneButton Configure(IntegrationProvider provider) =>
            new("Manage feeds and lists", default) { Href = Href, SameTab = true };
    }

    private static PaneButton FollowFeed { get; } = new("Follow a feed", default) { Href = Href, SameTab = true };

    public override string Id => SectionId;
    public override string Title => "News sources";
    public override string ProviderGroup => SectionId;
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
            new("Follow a feed", default) { Href = Href, SameTab = true },
            providers.Where(choice => choice.Provider.SetupCapabilities.Contains(typeof(IFeedEntriesFeature)))));
    }
}
