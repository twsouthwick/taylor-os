using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Today;
using static TayOs.Components.Panes.InboxPaneMapping;

namespace TayOs.Components.Panes.Today;

internal static class TodayPaneInputs
{
    internal static IServiceCollection AddTodayPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton(new TodayPaneFeatures(services.HasJob(MailJobKinds.SyncInbox),
            services.HasJob(CalendarJobKinds.SyncCalendar), services.HasJob(NewsJobKinds.RefreshNews)));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAssistanceUsage, DailyEditionUsage>());
        return services;
    }

    private sealed class DailyEditionUsage(IEnumerable<ITodayPaperSchedule> schedules) : IAssistanceUsage
    {
        public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.TodayPaperSchedule];

        public async Task<string?> ReadReasonAsync(ITayOsUser user, IntegrationProvider provider, CancellationToken ct) =>
            provider.Capabilities.Contains(typeof(IChatClient)) &&
            schedules.SingleOrDefault() is { } schedule && await schedule.ReadAsync(user, ct) is { Enabled: true }
                ? "Your daily Today Paper edition needs this service." : null;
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
        ConnectedAccountSettings accounts, ITransientFailureDetector transientFailures) : ITodayPaneInbox
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserMail>() is { } mail)
                user.Features.Set<ITodayPaneInbox>(ActivatorUtilities.CreateInstance<TodayPaneInbox>(services, mail.Inbox, mail.Briefings));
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
            return new(ToPaneMailboxes(result.Mailboxes, accounts), page with { Messages = messages });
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
