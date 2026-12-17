using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal enum InboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

internal sealed record InboxMailboxView(
    string Alias, string Provider, string DisplayName, InboxSyncStatus Status,
    DateTimeOffset? LastSuccessAtUtc, DateTimeOffset? LastAttemptAtUtc, string? LastError);

internal sealed record InboxMessageView(
    string MailboxAlias, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, bool IsRead,
    DateTimeOffset? HandledAtUtc, MessageAttention? Attention, CleanupSuggestion? Suggestion, string? Rationale)
{
    public InboxGroup Group => HandledAtUtc is not null ? InboxGroup.LeftAlone
        : Attention is { } attention && attention != MessageAttention.None ? InboxGroup.NeedsYou
        : Suggestion is CleanupSuggestion.Archive or CleanupSuggestion.Delete ? InboxGroup.SuggestedCleanup
        : InboxGroup.LeftAlone;

    public string StatusLabel => HandledAtUtc is not null ? "Handled"
        : Attention is null ? "Not classified yet"
        : Group switch
        {
            InboxGroup.NeedsYou => Attention switch
            {
                MessageAttention.Reply => "Reply",
                MessageAttention.TakeAction => "Take action",
                MessageAttention.Verify => "Verify",
                _ => "Read"
            },
            InboxGroup.SuggestedCleanup => Suggestion == CleanupSuggestion.Delete ? "Suggested: delete" : "Suggested: archive",
            _ => "Left alone"
        };
}

internal sealed record InboxOverview(IReadOnlyList<InboxMailboxView> Mailboxes, IReadOnlyList<InboxMessageView> Messages);

/// <summary>Changes read from the provider in one sync, applied atomically.</summary>
internal sealed record InboxSyncBatch(
    IReadOnlyCollection<InboxMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor, bool CursorReset);

internal sealed record ClassificationCandidate(int Ref, string MailboxAlias, string MessageId, int ContentVersion,
    string Sender, string Subject, string? Preview);

internal sealed class InboxStore(OwnerScopedDbContextFactory contexts, TimeProvider time)
{
    internal const int OverviewLimit = 1000;

    public async Task<InboxOverview> GetOverviewAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var mailboxes = await db.ConnectedAccounts.AsNoTracking()
            .OrderBy(a => a.Provider).ThenBy(a => a.Mailbox.DisplayName).ThenBy(a => a.ConnectionId)
            .Select(a => new { a.ConnectionId, a.Provider, a.Mailbox.DisplayName })
            .ToListAsync(ct);
        var states = await db.InboxSyncStates.AsNoTracking().ToDictionaryAsync(s => s.MailboxAlias, ct);
        var messages = await db.InboxMessages.AsNoTracking()
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(OverviewLimit)
            .Select(m => new InboxMessageView(m.MailboxAlias, m.ProviderMessageId, m.Sender, m.Subject, m.ReceivedAtUtc,
                m.IsRead, m.HandledAtUtc, m.Attention, m.Suggestion, m.ClassificationRationale))
            .ToListAsync(ct);
        return new InboxOverview(mailboxes.Select(a =>
        {
            states.TryGetValue(a.ConnectionId, out var state);
            return new InboxMailboxView(a.ConnectionId, a.Provider, a.DisplayName ?? "Connected account",
                state?.Status ?? InboxSyncStatus.NeverSynced, state?.LastSuccessAtUtc, state?.LastAttemptAtUtc, state?.LastError);
        }).ToList(), messages);
    }

    public async Task<string?> GetCursorAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.InboxSyncStates.Where(s => s.MailboxAlias == alias).Select(s => s.Cursor).SingleOrDefaultAsync(ct);
    }

    /// <summary>Applies one complete sync in a single transaction, so a failed read never leaves a partial snapshot.</summary>
    public async Task<(int Added, int Updated, int Removed)> ApplyAsync(Guid ownerId, string alias, InboxSyncBatch batch, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var state = await GetOrAddStateAsync(db, ownerId, alias, ct);
        var existing = await db.InboxMessages.Where(m => m.MailboxAlias == alias)
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);

        int added = 0, updated = 0, removed = 0;
        foreach (var message in batch.Upserts)
        {
            if (existing.TryGetValue(message.Id, out var record))
            {
                if (record.Sender != message.Sender || record.Subject != message.Subject || record.Preview != message.Preview)
                {
                    // A classification describes specific content; changed content must be classified again.
                    record.ContentVersion++;
                    record.Attention = null;
                    record.Suggestion = null;
                    record.ClassificationRationale = null;
                    record.ClassifiedAtUtc = null;
                    updated++;
                }
                else if (record.IsRead != message.IsRead || record.ReceivedAtUtc != message.ReceivedAt)
                {
                    updated++;
                }
                Copy(message, record, now);
            }
            else
            {
                var created = new InboxMessageRecord
                {
                    OwnerId = ownerId, MailboxAlias = alias, ProviderMessageId = message.Id, FirstSeenAtUtc = now
                };
                Copy(message, created, now);
                db.InboxMessages.Add(created);
                existing.Add(message.Id, created);
                added++;
            }
        }

        var keep = batch.IsFullSnapshot ? batch.Upserts.Select(m => m.Id).ToHashSet(StringComparer.Ordinal) : null;
        foreach (var (id, record) in existing)
        {
            if (batch.Removed.Contains(id) || (keep is not null && !keep.Contains(id)))
            {
                db.InboxMessages.Remove(record);
                removed++;
            }
        }

        state.Cursor = batch.Cursor;
        state.Status = InboxSyncStatus.Succeeded;
        state.LastAttemptAtUtc = now;
        state.LastSuccessAtUtc = now;
        state.LastError = null;
        if (batch.CursorReset)
        {
            state.CursorResets++;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (added, updated, removed);
    }

    /// <summary>Records a failed refresh. Messages and the cursor stay as they were.</summary>
    public async Task RecordFailureAsync(Guid ownerId, string alias, InboxSyncStatus status, string error, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        if (!await db.MailboxAccounts.AnyAsync(a => a.Alias == alias, ct))
        {
            return;
        }

        var state = await GetOrAddStateAsync(db, ownerId, alias, ct);
        state.Status = status;
        state.LastAttemptAtUtc = time.GetUtcNow();
        state.LastError = error.Length > 256 ? error[..256] : error;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Marks or unmarks a message as handled. This is Taylor OS state only and never reaches the provider.</summary>
    public async Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        DateTimeOffset? value = handled ? time.GetUtcNow() : null;
        return await db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.HandledAtUtc, value), ct) == 1;
    }

    /// <summary>Returns unclassified messages, numbered so model output can only refer to this batch.</summary>
    public async Task<IReadOnlyList<ClassificationCandidate>> GetUnclassifiedAsync(Guid ownerId, string alias, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var messages = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == alias && m.ClassifiedAtUtc == null && m.HandledAtUtc == null)
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(limit)
            .ToListAsync(ct);
        return messages.Select((m, index) => new ClassificationCandidate(index + 1, m.MailboxAlias, m.ProviderMessageId,
            m.ContentVersion, m.Sender, m.Subject, m.Preview)).ToList();
    }

    /// <summary>Saves validated classifications for content that has not changed since it was read.</summary>
    public async Task<int> SaveClassificationsAsync(Guid ownerId, IReadOnlyList<ClassificationCandidate> candidates,
        IReadOnlyList<MessageClassification> classifications, CancellationToken ct)
    {
        var byRef = candidates.ToDictionary(c => c.Ref);
        var now = time.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var saved = 0;
        foreach (var classification in classifications)
        {
            if (!byRef.TryGetValue(classification.Ref, out var candidate))
            {
                continue;
            }

            saved += await db.InboxMessages
                .Where(m => m.MailboxAlias == candidate.MailboxAlias && m.ProviderMessageId == candidate.MessageId
                    && m.ContentVersion == candidate.ContentVersion)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Attention, classification.Attention)
                    .SetProperty(m => m.Suggestion, classification.Suggestion)
                    .SetProperty(m => m.ClassificationRationale, classification.Rationale)
                    .SetProperty(m => m.ClassifiedAtUtc, now), ct);
        }
        return saved;
    }

    private static void Copy(InboxMessage message, InboxMessageRecord record, DateTimeOffset now)
    {
        record.Sender = message.Sender;
        record.Subject = message.Subject;
        record.Preview = message.Preview;
        record.ReceivedAtUtc = message.ReceivedAt;
        record.IsRead = message.IsRead;
        record.UpdatedAtUtc = now;
    }

    private static async Task<InboxSyncState> GetOrAddStateAsync(TayOsDbContext db, Guid ownerId, string alias, CancellationToken ct)
    {
        var state = await db.InboxSyncStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            state = new InboxSyncState { OwnerId = ownerId, MailboxAlias = alias, Status = InboxSyncStatus.NeverSynced };
            db.InboxSyncStates.Add(state);
        }
        return state;
    }
}
