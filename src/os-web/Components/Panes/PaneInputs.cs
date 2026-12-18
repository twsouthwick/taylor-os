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
        return services;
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
            (await store.ListAsync(ownerId, ct))
                .Select(account => new PaneAccount(account.DisplayName, ConnectedAccountSettings.Label(account.Provider),
                    settings.Find(account.Provider) is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Id}",
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Id}")).ToArray();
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
                accounts[i] = new(connection.Id, connection.Name, snapshot, connection.Excluded, connection.SyncedAt)
                {
                    RefreshDue = snapshot is not null && connection.SyncedAt is { } synced
                        && clock.GetUtcNow() - synced >= CalendarAgendaCache.RefreshInterval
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

    private sealed class MailPaneInbox(IInboxStore store) : IMailPaneInbox
    {
        public int PageSize => InboxQuery.PageSize;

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
            mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled);

    private static PaneInboxPage ToPanePage(InboxGroupPage page, PaneInboxGroup group) =>
        new(group, page.Total, page.Messages.Select(message => new PaneInboxMessage(message.MailboxAlias, message.MessageId,
            message.Sender, message.Subject, message.ReceivedAtUtc, message.IsRead, message.HandledAtUtc,
            message.Rationale, message.StatusLabel, message.ThreadCount)).ToArray());
}
