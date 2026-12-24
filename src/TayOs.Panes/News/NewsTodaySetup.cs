using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal sealed class NewsTodaySetup(INewsSubscriptionStore subscriptions, PaneRoutes routes) : ITodaySetupSource
{
    public TodaySetupChoice? Choice => routes.Href(NewsPaneView.Setup) is { } href ? new("Follow a feed", href) : null;

    public IReadOnlyList<ChangeTopic> Topics { get; } = [ChangeTopic.FeedSources];

    public Task<bool> HasSourcesAsync(CancellationToken ct) => subscriptions.HasSourcesAsync(ct);
}
