using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal sealed class NewsTodaySetup(INewsSubscriptionStore subscriptions, PaneRoutes routes) : ITodaySetupSource
{
    public TodaySetupChoice? Choice => routes.Href(NewsPaneView.Setup) is { } href ? new("Follow a feed", href) : null;

    public IReadOnlyList<ChangeTopic> Topics { get; } = [ChangeTopic.FeedSources];

    // Paused feeds, feeds that need sign-in and followed lists still count: they can be repaired in News.
    public async Task<bool> HasSourcesAsync(CancellationToken ct) =>
        (await subscriptions.ListAsync(ct)).Count > 0 || (await subscriptions.ListOpmlAsync(ct)).Count > 0;
}
