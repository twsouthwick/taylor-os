using System.Text.Json;

namespace TayOs.Mail;

/// <summary>What one sync of the watched folders did.</summary>
/// <param name="Stopped">Set when a save found the grant superseded, the job cancelled or its lease lost; the job stops.</param>
/// <param name="Retry">Whether a folder failed in a way a later attempt can fix, such as throttling.</param>
internal sealed record MailFolderSyncSummary(int Synced, int Failed, bool Retry, InboxWriteResult? Stopped = null);

/// <summary>
/// Syncs each watched folder from its own cursor after the Inbox, with the Inbox sync's paging, page limit and failure
/// handling. A folder's failure is recorded on that folder and leaves its last good copy; a rejected grant stops the whole
/// sync. It never writes to the provider.
/// </summary>
internal sealed class MailFolderSync(MailFolderStore store, ILogger<MailFolderSync> logger)
{
    public async Task<MailFolderSyncSummary> SyncAsync(string alias, IMailFoldersFeature? feature, InboxWriteFence fence, Guid jobId,
        CancellationToken ct)
    {
        var folders = await store.GetCursorsAsync(alias, ct);
        int synced = 0, failed = 0;
        var retry = false;
        foreach (var (folderId, watchId, cursor) in folders)
        {
            if (feature is null) break;
            MailFolderSyncBatch batch;
            try
            {
                try
                {
                    batch = await ReadAsync(feature, folderId, cursor, false, ct);
                }
                catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.CursorExpired && cursor is not null)
                {
                    logger.LogInformation("A folder cursor for job {JobId} expired; taking a new snapshot.", jobId);
                    batch = await ReadAsync(feature, folderId, null, true, ct);
                }
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
            {
                // The whole sync needs a reconnect; the job records it on the Inbox and this folder shows it too.
                await RecordFailureAsync(alias, folderId, watchId, InboxSyncStatus.Reconnect,
                    "Reconnect the account to resume folder sync.", fence);
                throw;
            }
            catch (AccountProviderException ex)
            {
                failed++;
                retry |= ex.Failure != AccountProviderFailure.NotFound;
                await RecordFailureAsync(alias, folderId, watchId, InboxSyncStatus.Failed, FailureMessage(ex.Failure), fence);
                if (ex.Failure == AccountProviderFailure.Throttled)
                {
                    // Don't keep calling a provider that asked to slow down; the retry syncs the rest.
                    break;
                }
                continue;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning("Folder sync for job {JobId} could not read the provider: {ExceptionType}.", jobId, ex.GetType().Name);
                failed++;
                retry = true;
                await RecordFailureAsync(alias, folderId, watchId, InboxSyncStatus.Failed, "The provider could not be reached. Sync will retry.",
                    fence);
                continue;
            }

            MailFolderApplyResult applied;
            try
            {
                applied = await store.ApplyAsync(alias, folderId, watchId, batch, fence, ct);
            }
            catch (Exception ex) when (TransientDatabaseFailure.IsNonTransientWriteFailure(ex))
            {
                logger.LogWarning("Folder sync for job {JobId} could not save its changes: {ExceptionType}.", jobId, ex.GetType().Name);
                failed++;
                retry = true;
                await RecordFailureAsync(alias, folderId, watchId, InboxSyncStatus.Failed,
                    "Taylor OS could not save the latest folder changes. Sync will retry.", fence);
                continue;
            }
            if (applied.Result != InboxWriteResult.Saved)
            {
                return new MailFolderSyncSummary(synced, failed, retry, applied.Result);
            }
            if (!applied.Unwatched)
            {
                synced++;
            }
        }
        var completed = retry ? InboxWriteResult.Saved : await store.CompleteHandoffsAsync(alias, fence, ct);
        return new MailFolderSyncSummary(synced, failed, retry, completed != InboxWriteResult.Saved ? completed : null);
    }

    internal static string FailureMessage(AccountProviderFailure failure) => failure switch
    {
        AccountProviderFailure.NotFound => "This folder no longer exists in the mailbox.",
        AccountProviderFailure.Throttled => "The provider asked Taylor OS to slow down. Sync will retry.",
        AccountProviderFailure.CursorExpired => "The provider rejected a new snapshot. Sync will retry.",
        AccountProviderFailure.Incomplete => "The provider or sync limit prevented a complete folder snapshot.",
        _ => "The provider was temporarily unavailable. Sync will retry."
    };

    private static async Task<MailFolderSyncBatch> ReadAsync(IMailFoldersFeature feature, string folderId, string? cursor, bool reset,
        CancellationToken ct)
    {
        Dictionary<string, MailFolderMessage> upserts = new(StringComparer.Ordinal);
        HashSet<string> removed = new(StringComparer.Ordinal);
        HashSet<string> excluded = new(StringComparer.Ordinal);
        var full = false;
        for (var page = 0; page < SyncInboxJobHandler.MaxPages; page++)
        {
            // The access token may expire during a long read; the feature refreshes it once and retries the page.
            var changes = await feature.ReadChangesAsync(folderId, cursor, ct);
            full |= changes.IsFullSnapshot;
            foreach (var message in changes.Upserts)
            {
                removed.Remove(message.Message.Id);
                excluded.Remove(message.Message.Id);
                upserts[message.Message.Id] = message;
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
                return new MailFolderSyncBatch(upserts.Values, removed, full, changes.NextCursor, reset)
                    { RemovedFromAllFolders = excluded };
            }
            cursor = changes.NextCursor;
        }

        // Like the Inbox: a backlog too large for one sync is replaced by a bounded snapshot.
        throw new AccountProviderException(full ? AccountProviderFailure.Transient : AccountProviderFailure.CursorExpired);
    }

    private async Task RecordFailureAsync(string alias, string folderId, Guid watchId, InboxSyncStatus status, string message,
        InboxWriteFence fence)
    {
        try
        {
            if (!await store.RecordFailureAsync(alias, folderId, watchId, status, message, fence, CancellationToken.None))
            {
                logger.LogInformation("Discarded a folder sync failure from a superseded grant or attempt, or an unwatched folder.");
            }
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex))
        {
            logger.LogWarning("Could not record the folder sync failure.");
        }
    }
}

/// <summary>The owner's choice of folders to sync beyond the Inbox, checked with the provider before a folder is watched.</summary>
internal sealed class MailFolderSelection(MailAccounts accounts, MailFolderStore store) : IMailFolderSelection
{
    public async Task<IReadOnlyList<MailFolderEntry>?> ListAsync(string alias, string? parentId, CancellationToken ct)
    {
        if (await FeatureAsync(alias, ct) is not { } feature)
        {
            return null;
        }
        var folders = await feature.ListAsync(parentId, ct);
        var watched = (await store.GetWatchedAsync(alias, ct)).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        return [.. folders.Select(f => new MailFolderEntry(f, f.IsInbox || watched.Contains(f.Id)))];
    }

    public Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct) => store.GetWatchedAsync(alias, ct);

    public async Task<MailFolderWatchResult> SetWatchedAsync(string alias, string folderId, bool watched, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderId);
        var grant = await accounts.GetGrantAsync(alias, ct);
        if (grant is null)
        {
            return MailFolderWatchResult.AccountNotFound;
        }
        if (!watched)
        {
            // Unwatching needs no provider call, so it works even after mail access was removed.
            await store.UnwatchAsync(alias, folderId, ct);
            return MailFolderWatchResult.Saved;
        }
        if (!grant.Access.HasFlag(ConnectedAccountAccess.MailRead))
        {
            return MailFolderWatchResult.MailReadRequired;
        }
        if (folderId.Length > 512)
        {
            return MailFolderWatchResult.FolderNotFound;
        }
        if ((await accounts.ResolveAsync(alias, ct))?.Folders is not { } feature)
        {
            return MailFolderWatchResult.CannotWatch;
        }
        var folder = await feature.GetAsync(folderId, ct);
        if (folder is null || folder.Id != folderId)
        {
            return MailFolderWatchResult.FolderNotFound;
        }
        if (!folder.CanWatch)
        {
            return MailFolderWatchResult.CannotWatch;
        }
        return await store.WatchAsync(alias, folder, ct) ? MailFolderWatchResult.Saved : MailFolderWatchResult.MailReadRequired;
    }

    private async Task<IMailFoldersFeature?> FeatureAsync(string alias, CancellationToken ct)
    {
        var grant = await accounts.GetGrantAsync(alias, ct);
        if (grant is null || !grant.Access.HasFlag(ConnectedAccountAccess.MailRead))
        {
            return null;
        }
        return (await accounts.ResolveAsync(alias, ct))?.Folders;
    }
}

internal static class MailFolderRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers the watched-folder selection and per-folder sync, which runs with each Inbox sync.</summary>
        internal ITayOsBuilder AddMailFolders()
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<MailFolderStore>();
            services.TryAddScoped<MailFolderSync>();
            services.TryAddScoped<IMailFolderSelection, MailFolderSelection>();
            services.TryAddScoped<IMailFolderBrowsing, MailFolderBrowsing>();
            return builder;
        }
    }
}
