using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TayOs.Mail;

/// <summary>
/// Reads Inbox changes for one owner's connected mailbox and saves them locally. It never writes to
/// the provider. Pages are applied in one transaction, so a failed refresh keeps the last good snapshot.
/// </summary>
internal sealed class SyncInboxJobHandler(
    MailEmbeddings embeddings,
    MailPlatform platform,
    ILogger<SyncInboxJobHandler> logger,
    ITransientFailureDetector failures) : IJobHandler<DashboardJobPayload>
{
    internal const int MaxPages = 200;

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var mail = UserMail.Of(context.User);
        var (accounts, inbox) = (mail.Accounts, mail.InboxSyncStore);
        var alias = context.Job.ConnectionAlias ?? throw new InvalidOperationException("Inbox sync requires a connection.");
        // Until the grant is read, failures are bound only to the lease; afterwards also to the grant revision.
        var lease = context.Job.Lease;
        var fence = new InboxWriteFence(null, lease.OwnerId, lease.JobId, lease.Token);
        try
        {
            var grant = await accounts.GetGrantAsync(alias, ct)
                ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            fence = fence with { GrantRevision = grant.Revision };
            if (!grant.Access.HasFlag(ConnectedAccountAccess.MailRead))
            {
                throw new JobFailedException("mail_read_access_required", "Add read mail access for this account before syncing its Inbox.");
            }
            var (account, binding) = await accounts.BindGrantAsync(grant, ct);
            if (binding == AccountGrantBindingStatus.RevisionChanged)
            {
                throw ConnectionChanged();
            }
            var changes = account?.Inbox ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);

            var (consent, snapshot) = await inbox.SyncConsentAsync(alias, grant.Revision, ct);
            var cursor = snapshot ? null : await inbox.GetCursorAsync(alias, ct);
            InboxSyncBatch batch;
            try
            {
                batch = await ReadAsync(changes, cursor, false, consent is not null, ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.CursorExpired && cursor is not null)
            {
                // The provider no longer accepts the cursor. Take a fresh snapshot; it replaces the old one only if it completes.
                logger.LogInformation("Inbox cursor for job {JobId} expired; taking a new snapshot.", context.Job.Id);
                batch = await ReadAsync(changes, null, true, consent is not null, ct);
            }

            InboxApplyResult applied;
            try
            {
                applied = await inbox.ApplyAsync(alias, batch with { TriageConsentId = consent }, fence, ct);
            }
            catch (DbUpdateException ex) when (!failures.IsTransient(ex))
            {
                // The transaction rolled back, so the last good snapshot stays. Show the failure instead of a silently stale Inbox.
                logger.LogWarning("Inbox sync job {JobId} could not save the mailbox changes: {ExceptionType}.", context.Job.Id, ex.GetType().Name);
                await RecordFailureAsync(inbox, alias, InboxSyncStatus.Failed, "Taylor OS could not save the latest Inbox changes. Sync will retry.", fence);
                throw;
            }

            switch (applied.Result)
            {
                case InboxWriteResult.ConnectionChanged:
                    // Read with a superseded grant; the next attempt reads with the current one.
                    throw ConnectionChanged();
                case InboxWriteResult.CancelRequested:
                    await RecordCancellationAsync(inbox, alias, fence);
                    throw new OperationCanceledException("The Inbox sync was cancelled.");
                case InboxWriteResult.LeaseLost:
                    throw new OperationCanceledException("The Inbox sync lost its lease; a newer attempt owns it.");
            }

            // Index the saved Inbox changes before folder sync, so a failing folder can't keep them unindexed.
            if (embeddings.Settings is not null && platform.AccountMetadata<MailThreadSource>(grant.Provider) is not null)
            {
                await context.User.Jobs.QueueAsync(new TabWorkRequest($"embed:{alias}:{context.Job.Id:N}", "mail", "Index Inbox", Kind: MailJobKinds.EmbedMessages,
                        ConnectionAlias: alias), ct);
            }

            // Watched folders sync after the Inbox, each from its own cursor. A rejected grant stops the whole sync.
            var folders = await mail.FolderSync.SyncAsync(alias, account.Folders, fence, context.Job.Id, ct);
            switch (folders.Stopped)
            {
                case InboxWriteResult.ConnectionChanged:
                    throw ConnectionChanged();
                case InboxWriteResult.CancelRequested:
                    await RecordCancellationAsync(inbox, alias, fence);
                    throw new OperationCanceledException("The Inbox sync was cancelled.");
                case InboxWriteResult.LeaseLost:
                    throw new OperationCanceledException("The Inbox sync lost its lease; a newer attempt owns it.");
            }

            // Sent syncs from its own cursor for conversation threads only, then missing bodies are read in a bounded batch.
            var extras = await mail.SentSync.SyncAsync(alias, account.Folders, account.MessageBodies, fence, context.Job.Id, ct);
            switch (extras.Stopped)
            {
                case InboxWriteResult.ConnectionChanged:
                    throw ConnectionChanged();
                case InboxWriteResult.CancelRequested:
                    await RecordCancellationAsync(inbox, alias, fence);
                    throw new OperationCanceledException("The Inbox sync was cancelled.");
                case InboxWriteResult.LeaseLost:
                    throw new OperationCanceledException("The Inbox sync lost its lease; a newer attempt owns it.");
            }
            if (folders.Retry || extras.Retry)
            {
                // The Inbox and the other folders were saved; the retry reads every folder from its saved cursor.
                throw new TransientJobException("Some folders could not be synced. Sync will retry.", "folder_sync_failed");
            }

            var detail = $"{applied.Added} new, {applied.Updated} updated, {applied.Removed} removed" + (batch.CursorReset ? " after a full refresh" : "")
                + (folders.Synced + folders.Failed == 0 ? ""
                    : $"; {folders.Synced} {(folders.Synced == 1 ? "folder" : "folders")} synced"
                        + (folders.Failed > 0 ? $", {folders.Failed} failed" : ""))
                + (extras.SentSynced ? "; Sent synced" : "")
                + (extras.BodiesSaved > 0 ? $"; {extras.BodiesSaved} message {(extras.BodiesSaved == 1 ? "text" : "texts")} saved" : "");
            return new JobOutcome(new JobResult([new TabSummary($"{context.Job.Id}-inbox", payload.Title, detail, null, payload.Source)], [], 1, 0),
                "Inbox synced. No mailbox changes were made.");
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ConnectionChanged)
        {
            throw ConnectionChanged();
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
            await RecordFailureAsync(inbox, alias, status, message, fence);
            if (status == InboxSyncStatus.Reconnect)
            {
                // The grant was rejected or revoked; cached content read with it must not be served again.
                await accounts.InvalidateCacheAsync(alias, CancellationToken.None);
                throw new JobReconnectException();
            }
            if (ex.Failure == AccountProviderFailure.Incomplete)
                throw new JobFailedException("incomplete_inbox", message);
            throw new TransientJobException();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Inbox sync job {JobId} could not read the provider: {ExceptionType}.", context.Job.Id, ex.GetType().Name);
            await RecordFailureAsync(inbox, alias, InboxSyncStatus.Failed, "The provider could not be reached. Sync will retry.", fence);
            throw new TransientJobException();
        }
        catch (Exception ex) when (failures.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            // The database is temporarily unavailable; nothing was saved. Let the durable retry policy try again.
            logger.LogWarning("Inbox sync job {JobId} hit a temporary database failure: {ExceptionType}.", context.Job.Id, ex.GetType().Name);
            await RecordFailureAsync(inbox, alias, InboxSyncStatus.Failed, "Taylor OS could not save the Inbox right now. Sync will retry.", fence);
            throw new TransientJobException("Taylor OS could not save the Inbox right now.", "database_unavailable");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Recorded only if the owner cancelled this attempt; shutdown and lease loss leave the state to the next attempt.
            await RecordCancellationAsync(inbox, alias, fence);
            throw;
        }
    }

    private static TransientJobException ConnectionChanged() =>
        new("The account was reconnected during sync. Sync will retry.", "connection_changed");

    private static async Task<InboxSyncBatch> ReadAsync(IInboxChangesFeature inboxChanges, string? cursor, bool reset, bool entireInbox,
        CancellationToken ct)
    {
        Dictionary<string, InboxMessage> upserts = new(StringComparer.Ordinal);
        HashSet<string> removed = new(StringComparer.Ordinal);
        HashSet<string> excluded = new(StringComparer.Ordinal);
        var full = false;
        for (var page = 0; page < MaxPages; page++)
        {
            // The access token may expire during a long read; the feature refreshes it once and retries the page.
            var changes = await inboxChanges.ReadChangesAsync(cursor, entireInbox, ct);

            full |= changes.IsFullSnapshot;
            foreach (var message in changes.Upserts)
            {
                removed.Remove(message.Id);
                excluded.Remove(message.Id);
                upserts[message.Id] = message;
            }
            foreach (var id in changes.Removed)
            {
                upserts.Remove(id);
                removed.Add(id);
            }
            foreach (var id in changes.RemovedFromAllFolders)
            {
                upserts.Remove(id);
                removed.Add(id);
                excluded.Add(id);
            }
            if (!changes.HasMore)
            {
                return new InboxSyncBatch(upserts.Values, removed, full, changes.NextCursor, reset)
                    { RemovedFromAllFolders = excluded };
            }
            cursor = changes.NextCursor;
        }

        // Too many changes to apply at once: a saved cursor is replaced by a bounded snapshot instead of
        // retrying the same backlog forever. A snapshot that is still too large can't be applied.
        throw new AccountProviderException(full
            ? entireInbox ? AccountProviderFailure.Incomplete : AccountProviderFailure.Transient
            : AccountProviderFailure.CursorExpired);
    }

    private async Task RecordFailureAsync(IInboxStore inbox, string alias, InboxSyncStatus status, string message, InboxWriteFence fence)
    {
        try
        {
            // Record the failure even when the job is being cancelled, so freshness stays truthful.
            if (!await inbox.RecordFailureAsync(alias, status, message, fence, CancellationToken.None))
            {
                logger.LogInformation("Discarded an Inbox sync failure from a superseded grant or attempt.");
            }
        }
        catch (Exception ex) when (failures.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync failure.");
        }
    }

    private async Task RecordCancellationAsync(IInboxStore inbox, string alias, InboxWriteFence fence)
    {
        try
        {
            await inbox.RecordFailureAsync(alias, InboxSyncStatus.Cancelled,
                "Sync was cancelled. Your saved Inbox was not changed.", fence, CancellationToken.None, onlyIfCancelRequested: true);
        }
        catch (Exception ex) when (failures.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Inbox sync cancellation.");
        }
    }
}
