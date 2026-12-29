using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public sealed class NewsConnections : IConnectionGroup
{
    public string Id => NewsSourcesSection.SectionId;
    public string Title => "News sources";
    public string Icon => "▤";
    public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.FeedSources, ChangeTopic.News];
    public bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
        capability == typeof(IFeedEntriesFeature) || capability == typeof(IFeedListFeature));
    public ConnectionDetail AddAction => new("Follow a news feed",
        [new OwnedConnectionControl<NewsSourcesSettingsTab>("follow-feed", new(ConnectionDetailKind.Add))]);
    public string AddDescription => "Read stories from a site you follow.";
    public ConnectionDetail GroupDetail => new("Lists and publishers",
        [new OwnedConnectionControl<NewsSourcesSettingsTab>("news-settings", new(ConnectionDetailKind.Group))]);
    public IReadOnlyList<PaneControl> RowDetail(string itemId) =>
        [new OwnedConnectionControl<NewsSourcesSettingsTab>($"feed-{itemId}", new(ConnectionDetailKind.Row, itemId))];

    // Following a feed can ask for a private feed's credentials, and a feed's detail holds its sign-in and edit forms.
    public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
        selection.Kind == ConnectionDetailKind.Group ? PaneDetailPresentation.Sheet : PaneDetailPresentation.TallSheet;

    public async Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct)
    {
        var feeds = await user.ReadFeedsAsync(ct);
        var subscriptions = (await user.News.Subscriptions.ListAsync(ct)).ToDictionary(feed => feed.Id);
        return ConnectionGroupRows.Saved([.. feeds.Where(feed => feed.Kind == FeedSourceKind.Feed)
            .Select(feed => new ConnectionRow(feed.Id.ToString("D"), feed.Title, feed.Url.Host,
                subscriptions.TryGetValue(feed.Id, out var subscription) ? NewsLabels.FeedAttention(subscription) : null))]);
    }
}
