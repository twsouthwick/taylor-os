using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes;

internal static class PaneInputRegistration
{
    internal static IServiceCollection AddPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPaneFailures, PaneFailures>();
        services.TryAddSingleton<IMailPaneInbox, MailPaneInbox>();
        services.TryAddSingleton<CleanupPlanStore>();
        services.TryAddSingleton<CleanupInstructionStore>();
        services.TryAddSingleton<IMailPaneCleanup, MailPaneCleanup>();
        services.TryAddSingleton<ITodayPaneInbox, TodayPaneInbox>();
        services.TryAddSingleton<IMailboxSelection, MailboxSelectionInput>();
        services.TryAddSingleton<IMailboxOperationStore, MailboxOperationService>();
        services.TryAddSingleton<IMailboxSelectionStore, MailboxSelectionStore>();
        services.TryAddSingleton<Mail.MailboxToolsFactory>();
        services.TryAddSingleton<NewsSubscriptionStore>();
        services.TryAddSingleton<NewsCredentialStore>();
        services.TryAddSingleton<INewsFetchCredentials>(sp => sp.GetRequiredService<NewsCredentialStore>());
        services.TryAddSingleton<NewsFetchCancellation>();
        services.TryAddSingleton<NewsPublisherSessionStore>();
        services.TryAddSingleton<INewsPublisherSessions>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.TryAddSingleton<INewsPublisherSessionSettings>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.AddOptions<NewsPublishersOptions>();
        services.TryAddSingleton<NewsPublisherCatalog>();
        if (!services.Any(service => service.ServiceType == typeof(INewsBrowserWorker)))
        {
            NewsBrowserClient.AddNewsBrowser(services);
        }
        services.TryAddSingleton<News.INewsPublisherSignIn, News.NewsPublisherSignIn>();
        services.TryAddSingleton(sp => new PublicHttpFetcher(new HttpClient(PublicHttpFetcher.CreateHandler()),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddScoped<News.INewsSubscriptionStore, News.NewsSubscriptions>();
        services.TryAddScoped<News.INewsCredentialSettings, News.NewsCredentialSettings>();
        services.TryAddSingleton<IAccountsPaneSource, AccountsPaneSource>();
        services.TryAddSingleton<CalendarAgendaCache>();
        services.TryAddSingleton<ICalendarPaneSource, CalendarPaneSource>();
        services.TryAddSingleton<IMessagesPaneSource, MessagesPaneSource>();
        services.TryAddSingleton<IMessageDigestStore, MessageDigestStore>();
        services.TryAddSingleton<IMessagesPaneDigest, MessagesPaneDigest>();
        return services;
    }

    private sealed class MessagesPaneSource(IMessageThreadSource threads) : IMessagesPaneSource
    {
        public TimeSpan ActiveWithin => MessageThreadLimits.DefaultActiveWithin;

        public async Task<PaneMessages> ListRecentAsync(Guid ownerId, CancellationToken ct)
        {
            var list = await threads.ListRecentThreadsAsync(ownerId, new MessageThreadQuery(ActiveWithin), ct);
            var connections = list.Connections.Select(connection => new PaneMessageConnection(connection.Alias,
                connection.DisplayName, connection.Source, connection.State, connection.LastSyncedAtUtc)).ToArray();
            // Only counts leave this adapter; message previews stay out of the pane.
            return new PaneMessages(connections, list.Threads.Select(ToPane).ToArray());
        }

        public async Task<IReadOnlyList<PaneMessageThread>> ReadThreadsAsync(Guid ownerId, IReadOnlyCollection<string> keys,
            CancellationToken ct)
        {
            if (keys.Count == 0)
            {
                return [];
            }

            // One read of the longest window finds digest threads that have dropped out of the recent list.
            var wanted = keys.ToHashSet(StringComparer.Ordinal);
            var list = await threads.ListRecentThreadsAsync(ownerId,
                new MessageThreadQuery(MessageThreadLimits.MaxActiveWithin, MaxThreads: null), ct);
            return list.Threads.Where(thread => wanted.Contains(thread.Key)).Select(ToPane).ToArray();
        }

        private static PaneMessageThread ToPane(MessageThread thread) => new(thread.Key, thread.Connection.Alias,
            thread.Connection.Source, thread.Subject, thread.Participants.Count, thread.Messages.Count,
            thread.LatestActivity, thread.NeedsYou);
    }

    private sealed class MessagesPaneDigest(IMessageDigestStore store, TimeProvider clock) : IMessagesPaneDigest
    {
        public async Task<PaneMessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            if (await store.ReadAsync(ownerId, ct) is not { } digest)
            {
                return null;
            }

            IReadOnlyDictionary<string, ActionItemState> states = digest.ActionItems.Count == 0
                ? new Dictionary<string, ActionItemState>() : await store.ReadActionItemStatesAsync(ownerId, ct);
            var threads = digest.Threads.ToDictionary(thread => thread.Key, StringComparer.Ordinal);
            return new PaneMessageDigest(digest.GeneratedAtUtc, digest.Topics.Select(topic => new PaneDigestTopic(topic.Title,
                topic.ThreadKeys.Select(key => threads[key]).Select(thread => new PaneDigestThread(thread.Key, thread.Subject,
                    thread.Summary, thread.NeedsYou, thread.LatestActivityUtc)).ToArray())).ToArray(), digest.OmittedThreads)
            {
                ActionItems = digest.ActionItems.Where(item => threads.ContainsKey(item.ThreadKey)).Select(item =>
                {
                    var thread = threads[item.ThreadKey];
                    return new PaneActionItem(item.Key, item.ThreadKey, thread.Subject, item.Action, item.AskedOf switch
                    {
                        ActionItemAssignee.Me => PaneActionAssignee.Me,
                        ActionItemAssignee.Other => PaneActionAssignee.Other,
                        _ => PaneActionAssignee.Unknown
                    }, item.Due, thread.LatestActivityUtc, states.GetValueOrDefault(item.Key) switch
                    {
                        ActionItemState.Done => PaneActionItemState.Done,
                        ActionItemState.Dismissed => PaneActionItemState.Dismissed,
                        _ => PaneActionItemState.Open
                    });
                }).ToArray()
            };
        }

        public Task<bool> SetActionItemStateAsync(Guid ownerId, string itemKey, PaneActionItemState state, CancellationToken ct) =>
            store.SetActionItemStateAsync(ownerId, itemKey, state switch
            {
                PaneActionItemState.Open => ActionItemState.Open,
                PaneActionItemState.Done => ActionItemState.Done,
                PaneActionItemState.Dismissed => ActionItemState.Dismissed,
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown action item state.")
            }, clock.GetUtcNow(), ct);
    }

    private sealed class PaneFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => TransientDatabaseFailure.IsTransient(exception);
        public bool IsSavedDataUnavailable(Exception exception) => exception is PersistenceAccessException;
    }

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, IConnectedAccountStore store) : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders { get; } =
            settings.Enabled.Select(provider => new AccountProvider(provider.Label,
                $"{ConnectedAccountOAuth.RoutePrefix}/{provider.Provider}/connect")).ToArray();

        public async Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct) =>
            (await store.ListAsync(ownerId, ct)).Select(account =>
            {
                var registration = settings.Find(account.Provider);
                var reconnect = registration is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Id}";
                var calendar = account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar);
                return new PaneAccount(account.DisplayName, ConnectedAccountSettings.Label(account.Provider), reconnect,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Id}",
                    registration is { CleanupScopeList.Length: > 0 }
                        ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/enable-cleanup/{account.Id}" : null,
                    account.CleanupEnabled, calendar,
                    // A reconnect requests mail and calendar together, so it is how an older grant gains calendar.
                    !calendar && registration is { CalendarScopeList.Length: > 0 } ? reconnect : null);
            }).ToArray();
    }

    private sealed class CalendarPaneSource(CalendarStore store, CalendarAgendaCache agenda, TimeProvider clock) : ICalendarPaneSource
    {
        // Durable settings come from PostgreSQL; events only from the shared cache, so a miss reads as null.
        public async Task<CalendarAccount[]> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            var connections = await store.ReadAsync(ownerId, ct);
            var accounts = new CalendarAccount[connections.Length];
            for (var i = 0; i < connections.Length; i++)
            {
                var connection = connections[i];
                var snapshot = await agenda.ReadAsync(Scope(ownerId, connection), ct);
                var now = clock.GetUtcNow();
                var due = connection.SyncedAt is { } synced
                    && (snapshot is null || now - synced >= CalendarAgendaCache.RefreshInterval);
                accounts[i] = new(connection.Id, connection.Name, snapshot, connection.Excluded, connection.SyncedAt)
                {
                    RefreshKey = due ? CalendarAgendaCache.RefreshKey(connection.Id, connection.CacheGeneration, now) : null
                };
            }
            return accounts;
        }

        public async Task<bool> SetIncludedAsync(Guid ownerId, string alias, string calendarId, bool included, CancellationToken ct)
        {
            var connection = (await store.ReadAsync(ownerId, ct)).SingleOrDefault(c => c.Id == alias);
            var snapshot = connection is null ? null : await agenda.ReadAsync(Scope(ownerId, connection), ct);
            return snapshot?.Calendars.Any(c => c.Id == calendarId) == true
                && await store.SetIncludedAsync(ownerId, alias, calendarId, included, ct);
        }

        private static CacheScope Scope(Guid ownerId, CalendarSettings connection) =>
            CacheScope.Connection(ownerId, connection.Id, connection.CacheGeneration);
    }

    private sealed class MailboxSelectionInput(IMailboxSelectionStore selections, Mail.MailboxToolsFactory factory) : IMailboxSelection
    {
        public MailboxSelection? Load(Guid ownerId) => selections.Load(ownerId).SelectedAlias is { Length: > 0 } alias
            && !string.IsNullOrWhiteSpace(alias) ? Describe(ownerId, alias) : null;

        public MailboxSelection Select(Guid ownerId, string alias, DateTimeOffset selectedAtUtc)
        {
            selections.Save(ownerId, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = selectedAtUtc });
            return Describe(ownerId, alias);
        }

        private MailboxSelection Describe(Guid ownerId, string alias) => new(alias, factory.Create(ownerId, alias).MailboxStatus());
    }

    private sealed class MailPaneInbox(IInboxStore store, IMessageEmbeddingStore? embeddings = null, EmbeddingSettings? settings = null)
        : IMailPaneInbox
    {
        private const int SimilarLimit = 10;

        public int PageSize => InboxQuery.PageSize;

        public bool SimilarityEnabled => embeddings is not null && settings is not null;

        public async Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(Guid ownerId, string alias, string messageId, CancellationToken ct) =>
            !SimilarityEnabled ? []
            : (await embeddings!.FindSimilarMessagesAsync(ownerId, alias, messageId, SimilarLimit, ct))
                .Select(m => new PaneSimilarMessage(m.MessageId, m.Sender, m.Subject, m.ReceivedAtUtc, m.Similarity)).ToArray();

        public async Task<PaneInboxOverview> GetOverviewAsync(Guid ownerId, PaneInboxQuery query, CancellationToken ct)
        {
            var sort = query.Sort switch
            {
                PaneInboxSort.Newest => InboxSort.Newest,
                PaneInboxSort.Oldest => InboxSort.Oldest,
                PaneInboxSort.Sender => InboxSort.Sender,
                PaneInboxSort.Subject => InboxSort.Subject,
                _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sort, "Unknown Inbox sort.")
            };
            var result = await store.GetOverviewAsync(ownerId, new InboxQuery(query.Mailbox, query.Search, query.UnreadOnly,
                sort, query.Limits.ToDictionary(pair => ToStoreGroup(pair.Key), pair => pair.Value)), ct);
            return new(result.Mailboxes.Select(ToPaneMailbox).ToArray(), result.Groups.Select(page => ToPanePage(page, page.Group switch
            {
                InboxGroup.NeedsYou => PaneInboxGroup.NeedsYou,
                InboxGroup.SuggestedCleanup => PaneInboxGroup.SuggestedCleanup,
                InboxGroup.LeftAlone => PaneInboxGroup.LeftAlone,
                _ => throw new InvalidOperationException($"Unknown Inbox group: {page.Group}.")
            })).ToArray(), result.NeedsYouTotal);
        }

        public Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct) =>
            store.SetHandledAsync(ownerId, alias, messageId, handled, ct);

        private static InboxGroup ToStoreGroup(PaneInboxGroup group) => group switch
        {
            PaneInboxGroup.NeedsYou => InboxGroup.NeedsYou,
            PaneInboxGroup.SuggestedCleanup => InboxGroup.SuggestedCleanup,
            PaneInboxGroup.LeftAlone => InboxGroup.LeftAlone,
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Unknown Inbox group.")
        };
    }

    private sealed class MailPaneCleanup(CleanupPlanStore store, CleanupInstructionStore instructions) : IMailPaneCleanup
    {
        public async Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(Guid ownerId, string alias, CancellationToken ct) =>
            (await instructions.ListAsync(ownerId, alias, ct)).Select(i => new PaneCleanupInstruction(i.Id, i.MailboxAlias, i.Name, i.Text)).ToArray();

        public async Task<PaneCleanupInstructionResult> SaveInstructionAsync(Guid ownerId, string? alias, string name, string text,
            CancellationToken ct) => (await instructions.SaveAsync(ownerId, alias, name, text, ct)).Result switch
            {
                CleanupInstructionSaveResult.Saved => PaneCleanupInstructionResult.Saved,
                CleanupInstructionSaveResult.MailboxNotFound => PaneCleanupInstructionResult.MailboxNotFound,
                CleanupInstructionSaveResult.LimitReached => PaneCleanupInstructionResult.LimitReached,
                _ => PaneCleanupInstructionResult.Invalid
            };

        public Task<bool> DeleteInstructionAsync(Guid ownerId, Guid id, CancellationToken ct) => instructions.DeleteAsync(ownerId, id, ct);

        public async Task<PaneCleanupPlan?> GetLatestPlanAsync(Guid ownerId, string alias, CancellationToken ct) =>
            ToPanePlan(await store.GetLatestAsync(ownerId, alias, ct));

        public async Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid ownerId, Guid planId, string groupKey, bool keepSender, CancellationToken ct) =>
            ToPanePlan(await store.ExcludeGroupAsync(ownerId, planId, groupKey, keepSender, ct));

        public Task<bool> KeepSenderAsync(Guid ownerId, string alias, string messageId, CancellationToken ct) =>
            store.KeepSenderAsync(ownerId, alias, messageId, ct);

        public async Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(Guid ownerId, string alias, CancellationToken ct) =>
            (await store.ListPreferencesAsync(ownerId, alias, ct))
                .Select(p => new PaneSenderPreference(p.SenderKey, p.KeepAlways, p.Learned, p.Approved, p.Declined)).ToArray();

        public Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string sender, CancellationToken ct) =>
            store.ForgetSenderAsync(ownerId, alias, sender, ct);

        public Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct) =>
            store.ResetPreferencesAsync(ownerId, alias, ct);

        private static PaneCleanupPlan? ToPanePlan(CleanupPlanView? plan) => plan is null ? null
            : new(plan.Id, plan.MailboxAlias, plan.Status switch
            {
                CleanupPlanStatus.Prepared => PaneCleanupStatus.Prepared,
                CleanupPlanStatus.Confirmed => PaneCleanupStatus.Confirmed,
                CleanupPlanStatus.Applying => PaneCleanupStatus.Applying,
                CleanupPlanStatus.Applied => PaneCleanupStatus.Applied,
                _ => PaneCleanupStatus.Expired
            }, plan.ExpiresAtUtc, plan.Digest, plan.Omitted, plan.Groups.Select(group => new PaneCleanupGroup(group.Key, group.Sender,
                group.Subject, CleanupGrouping.DestinationLabel(group.DestinationId), group.Count, group.Excluded, group.Moved,
                group.Skipped, group.Failed, group.Unknown, group.MatchReason)).ToArray(), plan.Source == CleanupPlanSource.Agent);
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

    private static PaneInboxMailbox ToPaneMailbox(InboxMailboxView mailbox) =>
        new(mailbox.Alias, mailbox.DisplayName, ConnectedAccountSettings.Label(mailbox.Provider),
            mailbox.LastSuccessAtUtc, mailbox.LastError, mailbox.Status == InboxSyncStatus.NeverSynced,
            mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled, mailbox.CleanupEnabled);

    private static PaneInboxPage ToPanePage(InboxGroupPage page, PaneInboxGroup group) =>
        new(group, page.Total, page.Messages.Select(message => new PaneInboxMessage(message.MailboxAlias, message.MessageId,
            message.Sender, message.Subject, message.ReceivedAtUtc, message.IsRead, message.HandledAtUtc,
            message.Rationale, message.StatusLabel, message.ThreadCount, message.LeftAloneReason)).ToArray());
}
