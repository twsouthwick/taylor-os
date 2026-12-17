using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal enum InboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

internal sealed record InboxMailboxView(
    string Alias, string Provider, string DisplayName, InboxSyncStatus Status,
    DateTimeOffset? LastSuccessAtUtc, DateTimeOffset? LastAttemptAtUtc, string? LastError);

internal sealed record InboxMessageView(
    string MailboxAlias, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, bool IsRead,
    DateTimeOffset? HandledAtUtc, MailCategory? Attention, MailSuggestion? Suggestion, string? Rationale)
{
    public InboxGroup Group => HandledAtUtc is not null ? InboxGroup.LeftAlone
        : Attention is { } attention && attention != MailCategory.None ? InboxGroup.NeedsYou
        : Suggestion is MailSuggestion.Archive or MailSuggestion.Delete ? InboxGroup.SuggestedCleanup
        : InboxGroup.LeftAlone;

    public string StatusLabel => HandledAtUtc is not null ? "Handled"
        : Attention is null ? "Not classified yet"
        : Group switch
        {
            InboxGroup.NeedsYou => Attention switch
            {
                MailCategory.Reply => "Reply",
                MailCategory.TakeAction => "Take action",
                MailCategory.Verify => "Verify",
                _ => "Read"
            },
            InboxGroup.SuggestedCleanup => Suggestion == MailSuggestion.Delete ? "Suggested: delete" : "Suggested: archive",
            _ => "Left alone"
        };
}

internal sealed record InboxOverview(IReadOnlyList<InboxMailboxView> Mailboxes, IReadOnlyList<InboxMessageView> Messages);

/// <summary>Changes read from the provider in one sync, applied atomically.</summary>
internal sealed record InboxSyncBatch(
    IReadOnlyCollection<InboxMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor, bool CursorReset);

/// <summary>
/// The owner's local Inbox copy. It also feeds Copilot classification (<see cref="IMailContentSource"/>) and
/// stores its results (<see cref="IMailClassificationStore"/>); neither reaches the provider.
/// </summary>
internal sealed class InboxStore(OwnerScopedDbContextFactory contexts, TimeProvider time) : IMailContentSource, IMailClassificationStore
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

    /// <summary>
    /// Returns unhandled messages, unclassified first. Each ID binds the mailbox and content version, so a
    /// classification is saved only for the content that was read.
    /// </summary>
    public async Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var messages = await db.InboxMessages.AsNoTracking()
            .Where(m => m.HandledAtUtc == null && (connectionAlias == null || m.MailboxAlias == connectionAlias))
            .OrderBy(m => m.ClassifiedAtUtc != null).ThenByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(maxMessages)
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview })
            .ToListAsync(cancellationToken);
        return messages.Select(m => new MailContent($"{m.MailboxAlias}:{m.ContentVersion}:{m.ProviderMessageId}",
            m.Sender, m.Subject, m.Preview ?? "")).ToList();
    }

    public async Task SaveAsync(Guid ownerId, string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        foreach (var classification in classifications)
        {
            var parts = classification.MessageId.Split(':', 3);
            if (parts.Length != 3 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var version)
                || (connectionAlias is not null && parts[0] != connectionAlias))
            {
                continue;
            }

            var (alias, id) = (parts[0], parts[2]);
            await db.InboxMessages
                .Where(m => m.MailboxAlias == alias && m.ProviderMessageId == id && m.ContentVersion == version)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Attention, classification.Category)
                    .SetProperty(m => m.Suggestion, classification.Suggestion)
                    .SetProperty(m => m.ClassificationRationale, classification.Reason.Length > 300 ? classification.Reason[..300] : classification.Reason)
                    .SetProperty(m => m.ClassifiedAtUtc, now), cancellationToken);
        }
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
