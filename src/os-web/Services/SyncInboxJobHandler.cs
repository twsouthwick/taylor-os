using System.Text.Json;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Reads Inbox changes for one owner's connected mailbox and saves them locally. It never writes to
/// the provider. Pages are applied in one transaction, so a failed refresh keeps the last good snapshot.
/// </summary>
internal sealed class SyncInboxJobHandler(
    IConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    IInboxStore inbox,
    IAgentOrchestratorService orchestrator,
    IEnumerable<JobHandlerRegistration> jobHandlers,
    IServiceProvider services,
    IHttpClientFactory http,
    IDelegatedTokenRefresher tokenRefresher,
    TimeProvider time,
    ILogger<SyncInboxJobHandler> logger,
    InboxTriageStore? triage = null) : IJobHandler<DashboardJobPayload>
{
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const int MaxPages = 200;
    internal const long MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>Inbox sync reads mail, so every connection must grant it.</summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) => services
        .AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Required, "Mail.Read")
        .AddConnectedAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Required, "https://www.googleapis.com/auth/gmail.readonly");

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var ownerId = execution.OwnerId;
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Inbox sync requires a connection.");
        // Until the grant is read, failures are bound only to the lease; afterwards also to the grant revision.
        var fence = new InboxWriteFence(null, execution.Lease);
        try
        {
            var grant = await accounts.GetGrantAsync(ownerId, alias, ct)
                ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            fence = fence with { GrantRevision = grant.Revision };
            if ((grant.Capabilities & ConnectedAccountCapabilities.Mail) == 0)
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            var provider = services.GetKeyedService<IEmailProvider>(grant.Provider)
                ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            var client = http.CreateClient(HttpClientName);
            var tokens = new DelegatedAccessTokens(accounts, settings, tokenRefresher, time, logger, ownerId, grant, client);
            var mailbox = new EmailMailbox(ownerId, grant.ProviderAccountId);

            var (consent, snapshot) = triage is null ? ((Guid?)null, false) : await triage.SyncConsentAsync(ownerId, alias, grant.Revision, ct);
            var cursor = snapshot ? null : await inbox.GetCursorAsync(ownerId, alias, ct);
            InboxSyncBatch batch;
            try
            {
                batch = await ReadAsync(provider, client, tokens, mailbox, grant.Provider, cursor, false, consent is not null, ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.CursorExpired && cursor is not null)
            {
                // The provider no longer accepts the cursor. Take a fresh snapshot; it replaces the old one only if it completes.
                logger.LogInformation("Inbox cursor for job {JobId} expired; taking a new snapshot.", execution.Id);
                batch = await ReadAsync(provider, client, tokens, mailbox, grant.Provider, null, true, consent is not null, ct);
            }

            InboxApplyResult applied;
            try
            {
                applied = await inbox.ApplyAsync(ownerId, alias, batch with { TriageConsentId = consent }, fence, ct);
            }
            catch (Exception ex) when (PersistenceAccessException.IsNonTransientWriteFailure(ex))
            {
                // The transaction rolled back, so the last good snapshot stays. Show the failure instead of a silently stale Inbox.
                logger.LogWarning("Inbox sync job {JobId} could not save the mailbox changes: {ExceptionType}.", execution.Id, ex.GetType().Name);
                await RecordFailureAsync(ownerId, alias, InboxSyncStatus.Failed, "Taylor OS could not save the latest Inbox changes. Sync will retry.", fence);
                throw;
            }

            switch (applied.Result)
            {
                case InboxWriteResult.ConnectionChanged:
                    // Read with a superseded grant; the next attempt reads with the current one.
                    throw new TransientJobException("The account was reconnected during sync. Sync will retry.", "connection_changed");
                case InboxWriteResult.CancelRequested:
                    await RecordCancellationAsync(ownerId, alias, fence);
                    throw new OperationCanceledException("The Inbox sync was cancelled.");
                case InboxWriteResult.LeaseLost:
                    throw new OperationCanceledException("The Inbox sync lost its lease; a newer attempt owns it.");
            }

            if (jobHandlers.Any(handler => handler.Kind == JobKind.EmbedMessages))
            {
                await orchestrator.QueueAsync(ownerId,
                    new TabWorkRequest($"embed:{alias}:{execution.Id:N}", "mail", "Index Inbox", Kind: JobKind.EmbedMessages,
                        ConnectionAlias: alias), ct);
            }

            var detail = $"{applied.Added} new, {applied.Updated} updated, {applied.Removed} removed" + (batch.CursorReset ? " after a full refresh" : "");
            return new JobOutcome(new JobResult([new TabSummary($"{execution.Id}-inbox", payload.Title, detail, null, payload.Source)], [], 1, 0),
                "Inbox synced. No mailbox changes were made.");
        }
        catch (AccountProviderException ex)
        {
            var (status, message) = ex.Failure switch
            {
                AccountProviderFailure.ReconnectRequired => (InboxSyncStatus.Reconnect, "Reconnect the account to resume Inbox sync."),
                AccountProviderFailure.Throttled => (InboxSyncStatus.Failed, "The provider asked Taylor OS to slow down. Sync will retry."),
                AccountProviderFailure.CursorExpired => (InboxSyncStatus.Failed, "The provider rejected a new snapshot. Sync will retry."),
                AccountProviderFailure.Incomplete => (InboxSyncStatus.Failed, "The provider or sync limit prevented a complete Inbox snapshot. The previous briefing is unchanged."),
                _ => (InboxSyncStatus.Failed, "The provider was temporarily unavailable. Sync will retry.")
            };
            await RecordFailureAsync(ownerId, alias, status, message, fence);
            if (status == InboxSyncStatus.Reconnect)
            {
                // The grant was rejected or revoked; cached content read with it must not be served again.
                await accounts.BumpCacheGenerationAsync(ownerId, alias, CancellationToken.None);
                throw new JobReconnectException();
            }
            if (ex.Failure == AccountProviderFailure.Incomplete)
                throw new JobFailedException("incomplete_inbox", message);
            throw new TransientJobException();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Inbox sync job {JobId} could not read the provider: {ExceptionType}.", execution.Id, ex.GetType().Name);
            await RecordFailureAsync(ownerId, alias, InboxSyncStatus.Failed, "The provider could not be reached. Sync will retry.", fence);
            throw new TransientJobException();
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            // The database is temporarily unavailable; nothing was saved. Let the durable retry policy try again.
            logger.LogWarning("Inbox sync job {JobId} hit a temporary database failure: {ExceptionType}.", execution.Id, ex.GetType().Name);
            await RecordFailureAsync(ownerId, alias, InboxSyncStatus.Failed, "Taylor OS could not save the Inbox right now. Sync will retry.", fence);
            throw new TransientJobException("Taylor OS could not save the Inbox right now.", "database_unavailable");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Recorded only if the owner cancelled this attempt; shutdown and lease loss leave the state to the next attempt.
            await RecordCancellationAsync(ownerId, alias, fence);
            throw;
        }
    }

    private static async Task<InboxSyncBatch> ReadAsync(IEmailProvider provider, HttpClient client, DelegatedAccessTokens tokens,
        EmailMailbox mailbox, string providerName, string? cursor, bool reset, bool entireInbox, CancellationToken ct)
    {
        Dictionary<string, InboxMessage> upserts = new(StringComparer.Ordinal);
        HashSet<string> removed = new(StringComparer.Ordinal);
        var full = false;
        for (var page = 0; page < MaxPages; page++)
        {
            InboxChanges changes;
            var token = await tokens.GetAsync(ct);
            try
            {
                changes = await provider.ReadInboxChangesAsync(client, new InboxReadRequest(mailbox, providerName, token, cursor, entireInbox), ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && tokens.CanRetryRejected)
            {
                // The access token may have expired during a long read. Refresh once and retry this page.
                token = await tokens.RefreshAsync(ct);
                changes = await provider.ReadInboxChangesAsync(client, new InboxReadRequest(mailbox, providerName, token, cursor, entireInbox), ct);
            }

            full |= changes.IsFullSnapshot;
            foreach (var message in changes.Upserts)
            {
                removed.Remove(message.Id);
                upserts[message.Id] = message;
            }
            foreach (var id in changes.Removed)
            {
                upserts.Remove(id);
                removed.Add(id);
            }
            if (!changes.HasMore)
            {
                return new InboxSyncBatch(upserts.Values, removed, full, changes.NextCursor, reset);
            }
            cursor = changes.NextCursor;
        }

        // Too many changes to apply at once: a saved cursor is replaced by a bounded snapshot instead of
        // retrying the same backlog forever. A snapshot that is still too large can't be applied.
        throw new AccountProviderException(full
            ? entireInbox ? AccountProviderFailure.Incomplete : AccountProviderFailure.Transient
            : AccountProviderFailure.CursorExpired);
    }

    private async Task RecordFailureAsync(Guid ownerId, string alias, InboxSyncStatus status, string message, InboxWriteFence fence)
    {
        try
        {
            // Record the failure even when the job is being cancelled, so freshness stays truthful.
            if (!await inbox.RecordFailureAsync(ownerId, alias, status, message, fence, CancellationToken.None))
            {
                logger.LogInformation("Discarded an Inbox sync failure from a superseded grant or attempt.");
            }
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync failure.");
        }
    }

    private async Task RecordCancellationAsync(Guid ownerId, string alias, InboxWriteFence fence)
    {
        try
        {
            await inbox.RecordFailureAsync(ownerId, alias, InboxSyncStatus.Cancelled,
                "Sync was cancelled. Your saved Inbox was not changed.", fence, CancellationToken.None, onlyIfCancelRequested: true);
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync cancellation.");
        }
    }
}

internal sealed class InboxSyncOptions
{
    public bool ScheduleEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Enqueues SyncInbox jobs for connected mailboxes that are due, and the first SyncCalendar job for each account with
/// calendar access. It never reads mail or calendars itself.
/// </summary>
internal sealed class InboxSyncScheduler(
    IServiceScopeFactory scopes,
    IOptions<InboxSyncOptions> options,
    TimeProvider time,
    ILogger<InboxSyncScheduler> logger,
    JobSignals? signals = null) : BackgroundService
{
    private readonly InboxSyncOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ScheduleEnabled)
        {
            return;
        }

        var wake = signals?.InboxSchedule ?? new JobSignal();
        var poll = _options.Interval < TimeSpan.FromMinutes(1) ? _options.Interval : TimeSpan.FromMinutes(1);
        try
        {
            do
            {
                var next = wake.WaitAsync(poll, time, stoppingToken);
                try
                {
                    await EnqueueDueAsync(stoppingToken);
                    await using var scope = await scopes.CreateSystemScopeAsync();
                    var triage = scope.ServiceProvider.GetService<InboxTriageStore>();
                    if (triage is not null)
                    {
                        var orchestrator = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
                        foreach (var (owner, alias) in await triage.ListPendingAsync(stoppingToken))
                        {
                            try
                            {
                                await orchestrator.QueueAsync(owner, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                                    "Automatic Inbox triage", Kind: JobKind.TriageInbox, ConnectionAlias: alias), stoppingToken);
                            }
                            catch (InboxTriageNotDueException)
                            {
                                // The pending sweep completed or changed after the scheduler listed it.
                            }
                        }
                    }
                    await EnqueueFirstCalendarSyncsAsync(stoppingToken);
                }
                catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule Inbox sync; trying again later.");
                }
                await next;
            }
            while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> EnqueueDueAsync(CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        var schedule = scope.ServiceProvider.GetRequiredService<IInboxSyncScheduleStore>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var triage = scope.ServiceProvider.GetService<InboxTriageStore>();
        var now = time.GetUtcNow();
        var dueBefore = now - _options.Interval;
        var due = await schedule.ListDueAsync(dueBefore, ct);

        var slot = now.UtcTicks / _options.Interval.Ticks;
        var queued = 0;
        foreach (var (ownerId, alias) in due)
        {
            try
            {
                var backfill = triage is null ? null : await triage.PendingBackfillConsentAsync(ownerId, alias, ct);
                var requestId = backfill is { } consent ? $"inbox-sync:{alias}:{slot}:{consent:N}" : $"inbox-sync:{alias}:{slot}";
                await orchestrator.QueueAsync(ownerId, new TabWorkRequest(requestId, "mail", "Scheduled Inbox sync",
                    Kind: JobKind.SyncInbox, ConnectionAlias: alias), ct);
                queued++;
            }
            catch (InvalidOperationException)
            {
                // The account was removed after it was listed.
            }
        }
        return queued;
    }

    /// <summary>
    /// Queues the first calendar refresh for each newly connected (or newly calendar-enabled) account, so adding an
    /// account starts both Inbox and calendar sync. Later refreshes follow Today's agenda refresh interval.
    /// </summary>
    public async Task<int> EnqueueFirstCalendarSyncsAsync(CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        var schedule = scope.ServiceProvider.GetRequiredService<IInboxSyncScheduleStore>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var queued = 0;
        foreach (var (ownerId, alias, revision) in await schedule.ListFirstCalendarSyncsAsync(ct))
        {
            try
            {
                await orchestrator.QueueAsync(ownerId, new TabWorkRequest(JobAdmission.FirstCalendarSyncRequestId(alias, revision),
                    "Today", "Initial calendar refresh", Kind: JobKind.SyncCalendar, ConnectionAlias: alias)
                {
                    FirstCalendarSyncRevision = revision
                }, ct);
                queued++;
            }
            catch (InvalidOperationException)
            {
                // The account was removed, lost calendar access, reconnected or refreshed after it was listed.
            }
        }
        return queued;
    }
}
