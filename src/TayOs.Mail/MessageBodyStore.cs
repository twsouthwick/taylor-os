using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>One body read for <see cref="MessageBodyStore.SaveAsync"/>. <paramref name="Text"/> is set only when it was read.</summary>
internal sealed record MessageBodyRead(string MessageId, MessageBodyStatus Status, string? Text = null);

/// <summary>A body read stopped because its write fence no longer holds.</summary>
internal sealed class MessageBodyFenceException(InboxWriteResult result) : Exception("The body read is no longer authorized.")
{
    public InboxWriteResult Result { get; } = result;
}

/// <summary>
/// Saves synced messages' plain-text bodies. A body is saved only while its message is in the Inbox, a watched folder or Sent,
/// under the same grant and job lease fence as sync, so a stale read can't recreate a purged body. Bodies of messages that left
/// every synced folder are purged in the transaction that removed them. Nothing here contacts or writes to a provider.
/// </summary>
internal sealed class MessageBodyStore(IUserDbContextFactory contexts, TimeProvider time, ProtectedCache cache, MailPlatform platform,
    IOwnerChangePublisher ownerChanges, ICurrentUser currentUser)
{
    internal const string BodyField = "body";
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// The newest synced messages on <paramref name="alias"/> without a saved body, including failed reads that are due for
    /// another attempt.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListPendingAsync(string alias, int max, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var retryBefore = time.GetUtcNow() - RetryAfter;
        var bodies = db.MessageBodies.Where(b => b.MailboxAlias == alias
            && (b.Status != MessageBodyStatus.Failed || b.Attempts >= MaxAttempts || b.ReadAtUtc > retryBefore));
        var inbox = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == alias && !bodies.Any(b => b.ProviderMessageId == m.ProviderMessageId))
            .OrderByDescending(m => m.ReceivedAtUtc).Take(max)
            .Select(m => new { m.ProviderMessageId, m.ReceivedAtUtc }).ToListAsync(ct);
        var folders = await db.MailFolderMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == alias && !bodies.Any(b => b.ProviderMessageId == m.ProviderMessageId))
            .OrderByDescending(m => m.ReceivedAtUtc).Take(max)
            .Select(m => new { m.ProviderMessageId, m.ReceivedAtUtc }).ToListAsync(ct);
        var sent = await db.SentMailMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == alias && !bodies.Any(b => b.ProviderMessageId == m.ProviderMessageId))
            .OrderByDescending(m => m.ReceivedAtUtc).Take(max)
            .Select(m => new { m.ProviderMessageId, m.ReceivedAtUtc }).ToListAsync(ct);
        return [.. inbox.Concat(folders).Concat(sent)
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId, StringComparer.Ordinal)
            .Select(m => m.ProviderMessageId).Distinct(StringComparer.Ordinal).Take(max)];
    }

    /// <summary>Throws <see cref="MessageBodyFenceException"/> unless <paramref name="fence"/> still holds.</summary>
    public async Task CheckAsync(string alias, InboxWriteFence fence, CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            throw new MessageBodyFenceException(InboxWriteResult.LeaseLost);
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        await transaction.CommitAsync(ct);
        if (fenced != InboxWriteResult.Saved)
        {
            throw new MessageBodyFenceException(fenced);
        }
    }

    /// <summary>
    /// Saves the reads in one transaction while <paramref name="fence"/> holds. Reads for messages that are no longer synced are
    /// dropped, and a saved body is never replaced by a failure.
    /// </summary>
    public async Task<InboxWriteResult> SaveAsync(string alias, IReadOnlyList<MessageBodyRead> reads, InboxWriteFence fence,
        CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            return InboxWriteResult.LeaseLost;
        }
        if (reads.Count == 0)
        {
            return InboxWriteResult.Saved;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved)
        {
            return fenced;
        }

        var ids = reads.Select(r => r.MessageId).Distinct(StringComparer.Ordinal).ToList();
        var present = await SyncedIds(db, alias, ids, ct);
        var existing = await db.MessageBodies.Where(b => b.MailboxAlias == alias && ids.Contains(b.ProviderMessageId))
            .ToDictionaryAsync(b => b.ProviderMessageId, StringComparer.Ordinal, ct);
        var now = time.GetUtcNow();
        var changed = 0;
        foreach (var read in reads.Where(r => present.Contains(r.MessageId)))
        {
            if (!existing.TryGetValue(read.MessageId, out var row))
            {
                row = new MessageBodyRecord { OwnerId = ownerId, MailboxAlias = alias, ProviderMessageId = read.MessageId };
                existing.Add(read.MessageId, row);
                db.MessageBodies.Add(row);
            }
            else if (row.Status == MessageBodyStatus.Saved && read.Status != MessageBodyStatus.Saved)
            {
                continue;
            }

            row.Status = read.Status;
            row.ReadAtUtc = now;
            changed++;
            if (read.Status == MessageBodyStatus.Saved)
            {
                var text = MessageBodyText.Clean(read.Text, MessageBodyText.MaxLength, out var truncated);
                row.Body = Protector(ownerId, alias, read.MessageId).Protect(text);
                row.Truncated = truncated;
                row.Attempts = 0;
            }
            else
            {
                row.Body = null;
                row.Truncated = false;
                row.Attempts++;
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        // A failed or missing body changes an open conversation from Pending too.
        if (changed > 0)
        {
            ownerChanges.Publish(ownerId, MailChangeTopics.Inbox(alias));
        }
        return InboxWriteResult.Saved;
    }

    internal IDataProtector Protector(Guid ownerId, string alias, string messageId) =>
        cache.ForMailbox(ownerId, alias, BodyField, messageId);

    private static async Task<HashSet<string>> SyncedIds(TayOsDbContextBase db, string alias, IReadOnlyCollection<string> ids,
        CancellationToken ct)
    {
        var inbox = await db.InboxMessagesWithHandoffs.Where(m => m.MailboxAlias == alias && ids.Contains(m.ProviderMessageId))
            .Select(m => m.ProviderMessageId).ToListAsync(ct);
        var folders = await db.MailFolderMessages.Where(m => m.MailboxAlias == alias && ids.Contains(m.ProviderMessageId))
            .Select(m => m.ProviderMessageId).ToListAsync(ct);
        var sent = await db.SentMailMessages.Where(m => m.MailboxAlias == alias && ids.Contains(m.ProviderMessageId))
            .Select(m => m.ProviderMessageId).ToListAsync(ct);
        return [.. inbox.Concat(folders).Concat(sent)];
    }

    /// <summary>
    /// Deletes the mailbox's bodies whose message is no longer in the Inbox, a watched folder or Sent. Run it in the transaction
    /// that removed the messages, after saving their removal.
    /// </summary>
    internal static Task<int> PurgeOrphansAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        var inbox = db.InboxMessagesWithHandoffs;
        var folders = db.MailFolderMessages;
        var sent = db.SentMailMessages;
        return db.MessageBodies.Where(b => b.MailboxAlias == alias
                && !inbox.Any(m => m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId)
                && !folders.Any(m => m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId)
                && !sent.Any(m => m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId))
            .ExecuteDeleteAsync(ct);
    }
}
