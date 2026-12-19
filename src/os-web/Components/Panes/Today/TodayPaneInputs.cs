using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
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

    private sealed class TodayPaneInbox(InboxStore store, InboxBriefingStore briefings, ILogger<TodayPaneInbox> logger) : ITodayPaneInbox
    {
        public async Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct)
        {
            var result = await store.GetTodayAsync(ownerId, ct);
            var page = ToPanePage(result.NeedsYou, PaneInboxGroup.NeedsYou);
            var messages = page.Messages.Take(PaneInboxToday.DisplayLimit).ToArray();
            foreach (var group in messages.Select((message, index) => (message, index)).GroupBy(row => row.message.MailboxAlias))
            {
                try
                {
                    var briefing = await briefings.ReadAsync(ownerId, group.Key, ct);
                    if (briefing is null) continue;
                    var entries = briefing.Messages.Where(m => m.Section == BriefingSection.NeedsYou)
                        .ToDictionary(m => (m.Id, m.ContentVersion));
                    foreach (var (message, index) in group)
                    {
                        if (entries.TryGetValue((message.MessageId, message.ContentVersion), out var entry))
                        {
                            messages[index] = message with { BriefingWhy = entry.Why, BriefingSummary = entry.Summary };
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || TransientDatabaseFailure.IsTransient(ex))
                {
                    logger.LogWarning("Could not load optional Today briefing details ({FailureType}).", ex.GetType().Name);
                }
            }
            return new(result.Mailboxes.Select(ToPaneMailbox).ToArray(), page with { Messages = messages });
        }

        public async Task<Func<CancellationToken, Task<bool>>?> DismissAsync(Guid ownerId, PaneInboxMessage message,
            PaneInboxDismissal action, CancellationToken ct)
        {
            var disposition = action switch
            {
                PaneInboxDismissal.Handled => InboxDisposition.Handled,
                PaneInboxDismissal.NotForMe => InboxDisposition.NotForMe,
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            var undo = await store.DismissAsync(ownerId, message.MailboxAlias, message.MessageId, message.ContentVersion, disposition, ct);
            return undo is not null ? token => store.UndoDismissalAsync(ownerId, undo, token) : null;
        }
    }
}
