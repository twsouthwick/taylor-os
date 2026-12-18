using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using static TayOs.Components.Panes.InboxPaneMapping;

namespace TayOs.Components.Panes.Today;

internal static class TodayPaneInputs
{
    internal static IServiceCollection AddTodayPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<ITodayPaneInbox, TodayPaneInbox>();
        return services;
    }

    private sealed class TodayPaneInbox(InboxStore store) : ITodayPaneInbox
    {
        public async Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct)
        {
            var result = await store.GetTodayAsync(ownerId, ct);
            return new(result.Mailboxes.Select(ToPaneMailbox).ToArray(), ToPanePage(result.NeedsYou, PaneInboxGroup.NeedsYou));
        }

        public Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct) =>
            store.SetHandledAsync(ownerId, alias, messageId, handled, ct);
    }
}
