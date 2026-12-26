using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using static TayOs.Components.Panes.InboxPaneMapping;

namespace TayOs.Components.Panes.Today;

internal static class TodayPaneInputs
{
    internal static IServiceCollection AddTodayPaneInputs(this IServiceCollection services)
    {
        var mail = HasInput<IMailInbox>();
        services.TryAddSingleton(new TodayPaneFeatures(mail, HasInput<ICalendarAgenda>(), HasInput<INewsSubscriptionStore>()));
        return services;

        bool HasInput<T>() => services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(T));
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            TodayPaneInbox.Attach(context.Host, context.Services);
        }
    }

    private sealed class TodayPaneInbox(IMailInbox store, IInboxBriefings briefings, ILogger<TodayPaneInbox> logger,
        ConnectedAccountSettings accounts, ITransientFailureDetector transientFailures, IConnectedAccountAccessGaps gaps) : ITodayPaneInbox
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserMail>() is { } mail)
                user.Features.Set<ITodayPaneInbox>(ActivatorUtilities.CreateInstance<TodayPaneInbox>(services, mail.Inbox, mail.Briefings,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public async Task<PaneInboxToday> GetTodayAsync(CancellationToken ct)
        {
            var result = await store.GetTodayAsync(ct);
            var page = ToPanePage(result.NeedsYou, PaneInboxGroup.NeedsYou);
            var messages = page.Messages.Take(PaneInboxToday.DisplayLimit).ToArray();
            foreach (var group in messages.Select((message, index) => (message, index)).GroupBy(row => row.message.MailboxAlias))
            {
                try
                {
                    var briefing = await briefings.ReadAsync(group.Key, ct);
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
                catch (Exception ex) when (ex is InvalidOperationException || transientFailures.IsTransient(ex))
                {
                    logger.LogWarning("Could not load optional Today briefing details ({FailureType}).", ex.GetType().Name);
                }
            }
            return new(await ToPaneMailboxesAsync(result.Mailboxes, accounts, gaps, ct), page with { Messages = messages });
        }

        public async Task<Func<CancellationToken, Task<bool>>?> DismissAsync(PaneInboxMessage message,
            PaneInboxDismissal action, CancellationToken ct)
        {
            var disposition = action switch
            {
                PaneInboxDismissal.Handled => InboxDisposition.Handled,
                PaneInboxDismissal.NotForMe => InboxDisposition.NotForMe,
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            var undo = await store.DismissAsync(message.MailboxAlias, message.MessageId, message.ContentVersion, disposition, ct);
            return undo is not null ? token => store.UndoDismissalAsync(undo, token) : null;
        }
    }
}
