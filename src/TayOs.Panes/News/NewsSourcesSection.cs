using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.News;

public sealed class NewsSourcesSection : SettingsSectionView<NewsSourcesSettingsTab>, IOnboardingSource
{
    internal const string SectionId = "news";
    internal const string Href = "./" + SettingsPaneView.PaneId + "/" + SectionId;

    public override string Id => SectionId;
    public override string Title => "News sources";
    public override string Icon => "▤";
    public override UserFeatureRequirement ConfiguredWhen { get; } =
        UserFeatureRequirement.Any<IFeedSource>(NewsPaneView.RefreshFeedsAsync);

    public override IEnumerable<PaneControl> SetupActions
    {
        get
        {
            yield return new PaneButtonControl("follow-feed", PaneRegion.Main,
                new("Follow a feed", default) { Href = Href, SameTab = true });
        }
    }

    IReadOnlyList<ChangeTopic> IOnboardingSource.ChangeTopics => [ChangeTopic.FeedSources];

    public async Task<OnboardingContribution> ReadOnboardingAsync(ITayOsUser user, IReadOnlyList<IntegrationProviderChoice> providers,
        string returnPath, CancellationToken ct)
    {
        var feeds = await user.ReadFeedsAsync(ct);
        return new(feeds.Count, OnboardingCard.ForProviders("follow-feed", "Follow a news feed",
            "Keep up with updates from a site you trust. No account connection needed.",
            new("Follow a feed", default) { Href = Href, SameTab = true },
            providers.Where(choice => choice.Provider.SetupCapabilities.Contains(typeof(IFeedEntriesFeature))),
            "Enable a feed provider so Taylor OS can read feeds you choose to follow."));
    }
}
