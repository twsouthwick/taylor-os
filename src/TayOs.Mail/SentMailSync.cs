using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>
/// The mailbox's Sent folder copy, kept only so conversation threads include the owner's replies. Writes are fenced like Inbox
/// writes, on the grant and the job's lease. Sent rows never join the Inbox copy, so they aren't triaged, briefed or cleaned
/// up. Nothing here writes to the provider.
/// </summary>
internal sealed class SentMailStore(IUserDbContextFactory contexts, TimeProvider time, ProtectedCache cache, MailPlatform platform,
    IOwnerChangePublisher ownerChanges, ICurrentUser currentUser)
{
    internal const string PreviewField = "sent-preview";
    private const string CursorField = "sent-cursor";

    /// <summary>The saved cursor for <paramref name="folderId"/>, or null to take a snapshot.</summary>
    public async Task<string?> GetCursorAsync(string alias, string folderId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var state = await db.SentMailStates.AsNoTracking().Where(s => s.MailboxAlias == alias)
            .Select(s => new { s.FolderId, s.Cursor }).SingleOrDefaultAsync(ct);
        return state is { Cursor: { } stored } && state.FolderId == folderId
            && ProtectedCache.TryUnprotect(CursorProtector(ownerId, alias), stored, out var cursor) ? cursor : null;
    }

    /// <summary>
    /// Applies one complete Sent sync in a single transaction while <paramref name="fence"/> holds. A changed Sent folder ID
    /// replaces the saved copy.
    /// </summary>
    public async Task<InboxWriteResult> ApplyAsync(string alias, string folderId, MailFolderSyncBatch batch, InboxWriteFence fence,
        CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            return InboxWriteResult.LeaseLost;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved)
        {
            return fenced;
        }

        var now = time.GetUtcNow();
        var state = await db.SentMailStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            db.SentMailStates.Add(state = new SentMailStateRecord
            {
                MailboxAlias = alias, FolderId = folderId, Status = InboxSyncStatus.NeverSynced
            });
            await db.SaveChangesAsync(ct);
        }
        var full = batch.IsFullSnapshot;
        if (state.FolderId != folderId)
        {
            // The batch was read from a snapshot of the new folder, so the old folder's copy is replaced.
            state.FolderId = folderId;
            full = true;
        }

        await WatchedMailIndex.RemoveExcludedAsync(db, cache, alias, batch.RemovedFromAllFolders, ct);
        var upsertIds = batch.Upserts.Select(u => u.Message.Id).ToHashSet(StringComparer.Ordinal);
        var removedIds = batch.Removed.ToHashSet(StringComparer.Ordinal);
        var messages = db.SentMailMessages.Where(m => m.MailboxAlias == alias);
        if (!full)
        {
            messages = messages.Where(m => upsertIds.Contains(m.ProviderMessageId) || removedIds.Contains(m.ProviderMessageId));
        }
        var existing = await messages.ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        foreach (var upsert in batch.Upserts)
        {
            var message = upsert.Message;
            if (!existing.TryGetValue(message.Id, out var row))
            {
                row = new SentMailMessageRecord { OwnerId = ownerId, MailboxAlias = alias, ProviderMessageId = message.Id, FirstSeenAtUtc = now };
                existing.Add(message.Id, row);
                db.SentMailMessages.Add(row);
            }
            row.Sender = InboxText.Clean(message.Sender, 256);
            row.Subject = InboxText.Clean(message.Subject, 512);
            row.Preview = message.Preview is null ? null : cache.ForMailbox(ownerId, alias, PreviewField, message.Id).Protect(message.Preview);
            row.ReceivedAtUtc = message.ReceivedAt;
            row.ConversationId = message.ConversationId is { Length: > 0 and <= 512 } conversation ? conversation : null;
            row.UpdatedAtUtc = now;
        }
        foreach (var (id, row) in existing)
        {
            if (db.Entry(row).State != EntityState.Added && (removedIds.Contains(id) || (full && !upsertIds.Contains(id))))
            {
                db.SentMailMessages.Remove(row);
            }
        }

        state.Cursor = CursorProtector(ownerId, alias).Protect(batch.Cursor);
        state.Status = InboxSyncStatus.Succeeded;
        state.LastAttemptAtUtc = now;
        state.LastSuccessAtUtc = now;
        state.LastError = null;
        if (batch.CursorReset)
        {
            state.CursorResets++;
        }
        await db.SaveChangesAsync(ct);
        await MessageBodyStore.PurgeOrphansAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        ownerChanges.Publish(ownerId, MailChangeTopics.Inbox(alias));
        return InboxWriteResult.Saved;
    }

    /// <summary>Records a failed Sent sync, keeping the saved copy. A failure from a superseded grant or attempt is discarded.</summary>
    public async Task<bool> RecordFailureAsync(string alias, string folderId, InboxSyncStatus status, string error, InboxWriteFence fence,
        CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (!InboxStore.CanRecordFailure(fenced, onlyIfCancelRequested: false))
        {
            return false;
        }
        var state = await db.SentMailStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            db.SentMailStates.Add(state = new SentMailStateRecord { MailboxAlias = alias, FolderId = folderId });
        }
        state.Status = status;
        state.LastAttemptAtUtc = time.GetUtcNow();
        state.LastError = error.Length > 256 ? error[..256] : error;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private IDataProtector CursorProtector(Guid ownerId, string alias) => cache.ForMailbox(ownerId, alias, CursorField);
}

/// <summary>What one sync of the Sent folder and the body backfill did.</summary>
/// <param name="Retry">Whether a failure a later attempt can fix happened, such as throttling.</param>
/// <param name="Stopped">Set when a save found the grant superseded, the job cancelled or its lease lost; the job stops.</param>
internal sealed record MailExtrasSyncSummary(bool SentSynced, int BodiesSaved, bool Retry, InboxWriteResult? Stopped = null);

/// <summary>
/// After the Inbox and watched folders, syncs the Sent folder from its own cursor and reads a bounded batch of missing message
/// bodies. Each read is checked against the job's fence before it is sent. It only issues provider reads.
/// </summary>
internal sealed class SentMailSync(SentMailStore sent, MessageBodyStore bodies, ILogger<SentMailSync> logger,
    ITransientFailureDetector failures)
{
    /// <summary>The most bodies one sync reads, so a large backfill spreads over later syncs.</summary>
    internal const int MaxBodiesPerSync = 50;

    public async Task<MailExtrasSyncSummary> SyncAsync(string alias, IMailFoldersFeature? folders, IMessageBodyFeature? reader,
        InboxWriteFence fence, Guid jobId, CancellationToken ct)
    {
        var (synced, retry, stopped) = await SyncSentAsync(alias, folders, fence, jobId, ct);
        if (stopped is not null)
        {
            return new MailExtrasSyncSummary(synced, 0, retry, stopped);
        }
        var (saved, bodiesStopped) = await BackfillAsync(alias, reader, fence, jobId, ct);
        return new MailExtrasSyncSummary(synced, saved, retry, bodiesStopped);
    }

    private async Task<(bool Synced, bool Retry, InboxWriteResult? Stopped)> SyncSentAsync(string alias, IMailFoldersFeature? feature,
        InboxWriteFence fence, Guid jobId, CancellationToken ct)
    {
        if (feature?.SentFolderId is not { Length: > 0 } folderId)
        {
            return (false, false, null);
        }

        var cursor = await sent.GetCursorAsync(alias, folderId, ct);
        MailFolderSyncBatch batch;
        try
        {
            try
            {
                batch = await MailFolderSync.ReadAsync(feature, folderId, cursor, false, ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.CursorExpired && cursor is not null)
            {
                logger.LogInformation("The Sent cursor for job {JobId} expired; taking a new snapshot.", jobId);
                batch = await MailFolderSync.ReadAsync(feature, folderId, null, true, ct);
            }
        }
        catch (AccountProviderException ex) when (ex.Failure != AccountProviderFailure.ReconnectRequired)
        {
            await RecordFailureAsync(alias, folderId, MailFolderSync.FailureMessage(ex.Failure), fence);
            return (false, ex.Failure != AccountProviderFailure.NotFound, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Sent sync for job {JobId} could not read the provider: {ExceptionType}.", jobId, ex.GetType().Name);
            await RecordFailureAsync(alias, folderId, "The provider could not be reached. Sync will retry.", fence);
            return (false, true, null);
        }

        try
        {
            var applied = await sent.ApplyAsync(alias, folderId, batch, fence, ct);
            return applied == InboxWriteResult.Saved ? (true, false, null) : (false, false, applied);
        }
        catch (DbUpdateException ex) when (!failures.IsTransient(ex))
        {
            logger.LogWarning("Sent sync for job {JobId} could not save its changes: {ExceptionType}.", jobId, ex.GetType().Name);
            await RecordFailureAsync(alias, folderId, "Taylor OS could not save the latest Sent changes. Sync will retry.", fence);
            return (false, true, null);
        }
    }

    private async Task<(int Saved, InboxWriteResult? Stopped)> BackfillAsync(string alias, IMessageBodyFeature? reader,
        InboxWriteFence fence, Guid jobId, CancellationToken ct)
    {
        if (reader is null)
        {
            return (0, null);
        }

        var pending = await bodies.ListPendingAsync(alias, MaxBodiesPerSync, ct);
        List<MessageBodyRead> reads = [];
        InboxWriteResult? stopped = null;
        foreach (var id in pending)
        {
            try
            {
                var message = await reader.ReadBodyAsync(id, token => bodies.CheckAsync(alias, fence, token), ct);
                reads.Add(message.Id == id ? new(id, MessageBodyStatus.Saved, message.Body) : new(id, MessageBodyStatus.Failed));
            }
            catch (MessageBodyFenceException ex)
            {
                stopped = ex.Result;
                break;
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
            {
                // Keep the bodies read with the grant so far; the job then asks for a reconnect.
                await bodies.SaveAsync(alias, reads, fence, ct);
                throw;
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.Throttled)
            {
                // Don't keep calling a provider that asked to slow down; a later sync reads the rest.
                break;
            }
            catch (AccountProviderException ex)
            {
                reads.Add(new(id, ex.Failure == AccountProviderFailure.NotFound ? MessageBodyStatus.NotFound : MessageBodyStatus.Failed));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                // Counts as a failed attempt, so one unreachable message can't keep blocking older ones; a later sync reads the rest.
                logger.LogWarning("A message body read for job {JobId} failed: {ExceptionType}.", jobId, ex.GetType().Name);
                reads.Add(new(id, MessageBodyStatus.Failed));
                break;
            }
        }

        if (stopped is not null)
        {
            return (0, stopped);
        }
        var result = await bodies.SaveAsync(alias, reads, fence, ct);
        return result == InboxWriteResult.Saved
            ? (reads.Count(r => r.Status == MessageBodyStatus.Saved), null)
            : (0, result);
    }

    private async Task RecordFailureAsync(string alias, string folderId, string message, InboxWriteFence fence)
    {
        try
        {
            if (!await sent.RecordFailureAsync(alias, folderId, InboxSyncStatus.Failed, message, fence, CancellationToken.None))
            {
                logger.LogInformation("Discarded a Sent sync failure from a superseded grant or attempt.");
            }
        }
        catch (Exception ex) when (failures.IsTransient(ex))
        {
            logger.LogWarning("Could not record the Sent sync failure.");
        }
    }
}

internal static class SentMailRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers Sent folder sync and the message body backfill, which run with each Inbox sync.</summary>
        internal ITayOsBuilder AddSentMailAndBodies()
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<SentMailStore>();
            services.TryAddScoped<MessageBodyStore>();
            services.TryAddScoped<SentMailSync>();
            return builder;
        }
    }
}
