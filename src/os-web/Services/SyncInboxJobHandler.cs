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
    IServiceProvider services,
    IHttpClientFactory http,
    TimeProvider time,
    ILogger<SyncInboxJobHandler> logger) : IJobHandler<DashboardJobPayload>
{
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const int MaxPages = 200;
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var ownerId = execution.OwnerId;
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Inbox sync requires a connection.");
        try
        {
            var grant = await accounts.GetGrantAsync(ownerId, alias, ct)
                ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            var provider = services.GetKeyedService<IEmailProvider>(grant.Provider)
                ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            var client = http.CreateClient(HttpClientName);
            var token = await GetAccessTokenAsync(ownerId, grant, client, ct);
            var mailbox = new EmailMailbox(ownerId, grant.ProviderAccountId);

            var cursor = await inbox.GetCursorAsync(ownerId, alias, ct);
            InboxSyncBatch batch;
            try
            {
                batch = await ReadAsync(provider, client, new InboxReadRequest(mailbox, grant.Provider, token, cursor), false, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.CursorExpired && cursor is not null)
            {
                // The provider no longer accepts the cursor. Take a fresh snapshot; it replaces the old one only if it completes.
                logger.LogInformation("Inbox cursor for job {JobId} expired; taking a new snapshot.", execution.Id);
                batch = await ReadAsync(provider, client, new InboxReadRequest(mailbox, grant.Provider, token, null), true, ct);
            }

            int added, updated, removed;
            try
            {
                (added, updated, removed) = await inbox.ApplyAsync(ownerId, alias, batch, ct);
            }
            catch (DbUpdateException ex) when (!TransientDatabaseFailure.IsTransient(ex))
            {
                // The transaction rolled back, so the last good snapshot stays. Show the failure instead of a silently stale Inbox.
                logger.LogWarning("Inbox sync job {JobId} could not save the mailbox changes: {ExceptionType}.", execution.Id, ex.GetType().Name);
                await RecordFailureAsync(ownerId, alias, InboxSyncStatus.Failed, "Taylor OS could not save the latest Inbox changes. Sync will retry.");
                throw;
            }
            var detail = $"{added} new, {updated} updated, {removed} removed" + (batch.CursorReset ? " after a full refresh" : "");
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
            await RecordFailureAsync(ownerId, alias, status, message);
            if (status == InboxSyncStatus.Reconnect)
            {
                throw new JobReconnectException();
            }
            throw new TransientJobException();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Inbox sync job {JobId} could not read the provider: {ExceptionType}.", execution.Id, ex.GetType().Name);
            await RecordFailureAsync(ownerId, alias, InboxSyncStatus.Failed, "The provider could not be reached. Sync will retry.");
            throw new TransientJobException();
        }
    }

    private async Task<string> GetAccessTokenAsync(Guid ownerId, MailboxGrant grant, HttpClient client, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (grant.Tokens.ExpiresAtUtc > now + RefreshMargin)
        {
            return grant.Tokens.AccessToken;
        }

        var registration = settings.Find(grant.Provider) ?? throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        var refreshed = await DelegatedTokenRefresher.RefreshAsync(client, registration, grant.Tokens, now, ct);
        if (!await accounts.SaveRefreshedTokensAsync(ownerId, grant, refreshed, ct))
        {
            logger.LogInformation("The connection changed while its tokens were refreshed; the newer grant was kept.");
        }
        return refreshed.AccessToken;
    }

    private static async Task<InboxSyncBatch> ReadAsync(IEmailProvider provider, HttpClient client, InboxReadRequest request,
        bool reset, CancellationToken ct)
    {
        Dictionary<string, InboxMessage> upserts = new(StringComparer.Ordinal);
        HashSet<string> removed = new(StringComparer.Ordinal);
        var full = false;
        for (var page = 0; page < MaxPages; page++)
        {
            var changes = await provider.ReadInboxChangesAsync(client, request, ct);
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
            request = request with { Cursor = changes.NextCursor };
        }

        // Too many changes to apply at once: a saved cursor is replaced by a bounded snapshot instead of
        // retrying the same backlog forever. A snapshot that is still too large can't be applied.
        throw new EmailProviderException(full ? EmailProviderFailure.Transient : EmailProviderFailure.CursorExpired);
    }

    private async Task RecordFailureAsync(Guid ownerId, string alias, InboxSyncStatus status, string message)
    {
        try
        {
            // Record the failure even when the job is being cancelled, so freshness stays truthful.
            await inbox.RecordFailureAsync(ownerId, alias, status, message, CancellationToken.None);
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync failure.");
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
