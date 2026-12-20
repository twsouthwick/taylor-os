using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    IConnectedAccountBinder binder,
    IInboxStore inbox,
    IAgentOrchestratorService orchestrator,
    IEnumerable<JobRegistration> jobHandlers,
    ILogger<SyncInboxJobHandler> logger,
    InboxTriageStore? triage = null) : IJobHandler<DashboardJobPayload>
{
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const int MaxPages = 200;
    internal const long MaxResponseBytes = 16 * 1024 * 1024;

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var ownerId = execution.User.Id;
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Inbox sync requires a connection.");
        // Until the grant is read, failures are bound only to the lease; afterwards also to the grant revision.
        var fence = new InboxWriteFence(null, execution.Lease);
        try
        {
            var grant = await accounts.GetGrantAsync(alias, ct)
                ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            fence = fence with { GrantRevision = grant.Revision };
            // An unknown provider, or a grant without mail, has no Inbox to read until the owner reconnects.
            var changes = (await binder.BindAsync(grant, ct))?.Inbox
                ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);

            var (consent, snapshot) = triage is null ? ((Guid?)null, false) : await triage.SyncConsentAsync(alias, grant.Revision, ct);
            var cursor = snapshot ? null : await inbox.GetCursorAsync(alias, ct);
            InboxSyncBatch batch;
            try
            {
                batch = await ReadAsync(changes, cursor, false, consent is not null, ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.CursorExpired && cursor is not null)
            {
                // The provider no longer accepts the cursor. Take a fresh snapshot; it replaces the old one only if it completes.
                logger.LogInformation("Inbox cursor for job {JobId} expired; taking a new snapshot.", execution.Id);
                batch = await ReadAsync(changes, null, true, consent is not null, ct);
            }

            InboxApplyResult applied;
            try
            {
                applied = await inbox.ApplyAsync(alias, batch with { TriageConsentId = consent }, fence, ct);
            }
            catch (Exception ex) when (PersistenceAccessException.IsNonTransientWriteFailure(ex))
            {
                // The transaction rolled back, so the last good snapshot stays. Show the failure instead of a silently stale Inbox.
                logger.LogWarning("Inbox sync job {JobId} could not save the mailbox changes: {ExceptionType}.", execution.Id, ex.GetType().Name);
                await RecordFailureAsync(alias, InboxSyncStatus.Failed, "Taylor OS could not save the latest Inbox changes. Sync will retry.", fence);
                throw;
            }

            switch (applied.Result)
            {
                case InboxWriteResult.ConnectionChanged:
                    // Read with a superseded grant; the next attempt reads with the current one.
                    throw new TransientJobException("The account was reconnected during sync. Sync will retry.", "connection_changed");
                case InboxWriteResult.CancelRequested:
                    await RecordCancellationAsync(alias, fence);
                    throw new OperationCanceledException("The Inbox sync was cancelled.");
                case InboxWriteResult.LeaseLost:
                    throw new OperationCanceledException("The Inbox sync lost its lease; a newer attempt owns it.");
            }

            if (jobHandlers.Any(handler => handler.Kind == MailJobKinds.EmbedMessages))
            {
                await orchestrator.QueueAsync(new TabWorkRequest($"embed:{alias}:{execution.Id:N}", "mail", "Index Inbox", Kind: MailJobKinds.EmbedMessages,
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
            await RecordFailureAsync(alias, status, message, fence);
            if (status == InboxSyncStatus.Reconnect)
            {
                // The grant was rejected or revoked; cached content read with it must not be served again.
                await accounts.BumpCacheGenerationAsync(alias, CancellationToken.None);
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
            await RecordFailureAsync(alias, InboxSyncStatus.Failed, "The provider could not be reached. Sync will retry.", fence);
            throw new TransientJobException();
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            // The database is temporarily unavailable; nothing was saved. Let the durable retry policy try again.
            logger.LogWarning("Inbox sync job {JobId} hit a temporary database failure: {ExceptionType}.", execution.Id, ex.GetType().Name);
            await RecordFailureAsync(alias, InboxSyncStatus.Failed, "Taylor OS could not save the Inbox right now. Sync will retry.", fence);
            throw new TransientJobException("Taylor OS could not save the Inbox right now.", "database_unavailable");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Recorded only if the owner cancelled this attempt; shutdown and lease loss leave the state to the next attempt.
            await RecordCancellationAsync(alias, fence);
            throw;
        }
    }

    private static async Task<InboxSyncBatch> ReadAsync(IInboxChangesFeature inboxChanges, string? cursor, bool reset, bool entireInbox,
        CancellationToken ct)
    {
        Dictionary<string, InboxMessage> upserts = new(StringComparer.Ordinal);
        HashSet<string> removed = new(StringComparer.Ordinal);
        var full = false;
        for (var page = 0; page < MaxPages; page++)
        {
            // The access token may expire during a long read; the feature refreshes it once and retries the page.
            var changes = await inboxChanges.ReadChangesAsync(cursor, entireInbox, ct);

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

    private async Task RecordFailureAsync(string alias, InboxSyncStatus status, string message, InboxWriteFence fence)
    {
        try
        {
            // Record the failure even when the job is being cancelled, so freshness stays truthful.
            if (!await inbox.RecordFailureAsync(alias, status, message, fence, CancellationToken.None))
            {
                logger.LogInformation("Discarded an Inbox sync failure from a superseded grant or attempt.");
            }
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync failure.");
        }
    }

    private async Task RecordCancellationAsync(string alias, InboxWriteFence fence)
    {
        try
        {
            await inbox.RecordFailureAsync(alias, InboxSyncStatus.Cancelled,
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
/// Queues automatic Inbox triage for mailboxes whose owner consented and whose latest sync hasn't been triaged. It wakes
/// when a sync or triage completes or triage is turned on, and never reads mail itself.
/// </summary>
internal sealed class InboxTriageScheduler(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<InboxTriageScheduler> logger,
    JobSignals? signals = null) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wake = signals?.InboxSchedule ?? new JobSignal();
        try
        {
            do
            {
                var next = wake.WaitAsync(Poll, time, stoppingToken);
                try
                {
                    await EnqueuePendingAsync(stoppingToken);
                }
                catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule Inbox triage; trying again later.");
                }
                await next;
            }
            while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> EnqueuePendingAsync(CancellationToken ct)
    {
        IReadOnlyList<(TayOsUser User, string Alias)> pending;
        await using (var scope = await scopes.CreateSystemScopeAsync())
        {
            pending = await scope.ServiceProvider.GetRequiredService<IInboxTriageScheduleStore>().ListPendingTriageAsync(ct);
        }

        var queued = 0;
        foreach (var (user, alias) in pending)
        {
            try
            {
                await using var userScope = await scopes.CreateUserScopeAsync(user);
                await userScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>()
                    .QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                        "Automatic Inbox triage", Kind: MailJobKinds.TriageInbox, ConnectionAlias: alias), ct);
                queued++;
            }
            catch (InboxTriageNotDueException)
            {
                // The pending sweep completed or changed after the scheduler listed it.
            }
        }
        return queued;
    }
}

internal static class InboxSyncExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Schedules Inbox sync for every account with <see cref="IInboxChangesFeature"/>, and automatic triage after it,
        /// from the "InboxSync" settings.
        /// </summary>
        public IServiceCollection AddInboxSync(IConfiguration configuration)
        {
            var options = configuration.GetSection("InboxSync").Get<InboxSyncOptions>() ?? new();
            if (options.Interval < AccountSyncSchedule.MinimumInterval)
            {
                throw new InvalidOperationException("Inbox sync requires an interval of at least one minute.");
            }
            if (options.ScheduleEnabled)
            {
                services.AddAccountSync<IInboxChangesFeature>(MailJobKinds.SyncInbox, options.Interval, "mail", "Scheduled Inbox sync");
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, InboxTriageScheduler>());
            }
            return services;
        }
    }
}
