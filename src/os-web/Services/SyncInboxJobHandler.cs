using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Reads Inbox changes for one owner's connected mailbox and saves them locally. It never writes to
/// the provider. Pages are applied in one transaction, so a failed refresh keeps the last good snapshot.
/// </summary>
internal sealed class SyncInboxJobHandler(
    ConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    InboxStore inbox,
    IAgentOrchestratorService orchestrator,
    IEnumerable<JobHandlerRegistration> jobHandlers,
    IServiceProvider services,
    IHttpClientFactory http,
    TimeProvider time,
    ILogger<SyncInboxJobHandler> logger) : IJobHandler<DashboardJobPayload>
{
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const int MaxPages = 200;
    internal const long MaxResponseBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var ownerId = execution.OwnerId;
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Inbox sync requires a connection.");
        // Until the grant is read, failures are bound only to the lease; afterwards also to the grant revision.
        var fence = new InboxWriteFence(null, execution.LockLeaseAsync);
        try
        {
            var grant = await accounts.GetGrantAsync(ownerId, alias, ct)
                ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            fence = fence with { GrantRevision = grant.Revision };
            var provider = services.GetKeyedService<IEmailProvider>(grant.Provider)
                ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            var client = http.CreateClient(HttpClientName);
            var tokens = new AccessTokens(accounts, settings, time, logger, ownerId, grant, client);
            var mailbox = new EmailMailbox(ownerId, grant.ProviderAccountId);

            var cursor = await inbox.GetCursorAsync(ownerId, alias, ct);
            InboxSyncBatch batch;
            try
            {
                batch = await ReadAsync(provider, client, tokens, mailbox, grant.Provider, cursor, false, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.CursorExpired && cursor is not null)
            {
                // The provider no longer accepts the cursor. Take a fresh snapshot; it replaces the old one only if it completes.
                logger.LogInformation("Inbox cursor for job {JobId} expired; taking a new snapshot.", execution.Id);
                batch = await ReadAsync(provider, client, tokens, mailbox, grant.Provider, null, true, ct);
            }

            InboxApplyResult applied;
            try
            {
                applied = await inbox.ApplyAsync(ownerId, alias, batch, fence, ct);
            }
            catch (DbUpdateException ex) when (!TransientDatabaseFailure.IsTransient(ex))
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
        catch (EmailProviderException ex)
        {
            var (status, message) = ex.Failure switch
            {
                EmailProviderFailure.ReconnectRequired => (InboxSyncStatus.Reconnect, "Reconnect the account to resume Inbox sync."),
                EmailProviderFailure.Throttled => (InboxSyncStatus.Failed, "The provider asked Taylor OS to slow down. Sync will retry."),
                EmailProviderFailure.CursorExpired => (InboxSyncStatus.Failed, "The provider rejected a new snapshot. Sync will retry."),
                _ => (InboxSyncStatus.Failed, "The provider was temporarily unavailable. Sync will retry.")
            };
            await RecordFailureAsync(ownerId, alias, status, message, fence);
            if (status == InboxSyncStatus.Reconnect)
            {
                // The grant was rejected or revoked; cached content read with it must not be served again.
                await accounts.BumpCacheGenerationAsync(ownerId, alias, CancellationToken.None);
                throw new JobReconnectException();
            }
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

    private static async Task<InboxSyncBatch> ReadAsync(IEmailProvider provider, HttpClient client, AccessTokens tokens,
        EmailMailbox mailbox, string providerName, string? cursor, bool reset, CancellationToken ct)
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
                changes = await provider.ReadInboxChangesAsync(client, new InboxReadRequest(mailbox, providerName, token, cursor), ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && tokens.CanRetryRejected)
            {
                // The access token may have expired during a long read. Refresh once and retry this page.
                token = await tokens.RefreshAsync(ct);
                changes = await provider.ReadInboxChangesAsync(client, new InboxReadRequest(mailbox, providerName, token, cursor), ct);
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
        throw new EmailProviderException(full ? EmailProviderFailure.Transient : EmailProviderFailure.CursorExpired);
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

    /// <summary>The access token for one sync. It is refreshed before it expires and at most once after a rejection.</summary>
    private sealed class AccessTokens(ConnectedAccountStore accounts, ConnectedAccountSettings settings, TimeProvider time, ILogger logger,
        Guid ownerId, MailboxGrant grant, HttpClient client)
    {
        private bool _retried;

        public bool CanRetryRejected => !_retried && !string.IsNullOrEmpty(grant.Tokens.RefreshToken);

        public async Task<string> GetAsync(CancellationToken ct) =>
            grant.Tokens.ExpiresAtUtc > time.GetUtcNow() + RefreshMargin ? grant.Tokens.AccessToken : await RenewAsync(ct);

        public Task<string> RefreshAsync(CancellationToken ct)
        {
            _retried = true;
            return RenewAsync(ct);
        }

        private async Task<string> RenewAsync(CancellationToken ct)
        {
            var registration = settings.Find(grant.Provider) ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            var refreshed = await DelegatedTokenRefresher.RefreshAsync(client, registration, grant.Tokens, time.GetUtcNow(), ct);
            var saved = await accounts.SaveRefreshedTokensAsync(ownerId, grant, refreshed, ct);
            if (saved is null)
            {
                // The connection changed; keep using the refreshed token for this attempt. Its writes are revision-fenced.
                logger.LogInformation("The connection changed while its tokens were refreshed; the newer grant was kept.");
            }
            grant = saved ?? grant with { Tokens = refreshed };
            return refreshed.AccessToken;
        }
    }
}

internal sealed class InboxSyncOptions
{
    public bool ScheduleEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>Enqueues SyncInbox jobs for connected mailboxes that are due. It never reads mail itself.</summary>
internal sealed class InboxSyncScheduler(
    IDbContextFactory<TayOsDbContext> contexts,
    IAgentOrchestratorService orchestrator,
    IOptions<InboxSyncOptions> options,
    TimeProvider time,
    ILogger<InboxSyncScheduler> logger) : BackgroundService
{
    private readonly InboxSyncOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ScheduleEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(_options.Interval < TimeSpan.FromMinutes(1) ? _options.Interval : TimeSpan.FromMinutes(1), time);
        try
        {
            do
            {
                try
                {
                    await EnqueueDueAsync(stoppingToken);
                }
                catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule Inbox sync; trying again later.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> EnqueueDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var dueBefore = now - _options.Interval;
        List<(Guid OwnerId, string Alias)> due;
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            // The scheduler reads across owners only to decide what to enqueue; each job runs owner-scoped.
            due = (await db.ConnectedAccounts.IgnoreQueryFilters().AsNoTracking()
                .Where(a => !db.InboxSyncStates.IgnoreQueryFilters().Any(s => s.OwnerId == a.OwnerId && s.MailboxAlias == a.ConnectionId
                    && (s.Status == InboxSyncStatus.Reconnect || s.LastAttemptAtUtc > dueBefore)))
                .Where(a => !db.Jobs.IgnoreQueryFilters().Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.ConnectionId
                    && j.Kind == JobKind.SyncInbox && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)))
                .Select(a => new { a.OwnerId, a.ConnectionId })
                .ToListAsync(ct)).Select(a => (a.OwnerId, a.ConnectionId)).ToList();
        }

        var slot = now.UtcTicks / _options.Interval.Ticks;
        var queued = 0;
        foreach (var (ownerId, alias) in due)
        {
            try
            {
                await orchestrator.QueueAsync(ownerId, new TabWorkRequest($"inbox-sync:{alias}:{slot}", "mail", "Scheduled Inbox sync",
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
}
