using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>One thread's validated summary. Subject and summary are shown as generated content, never as instructions.</summary>
internal sealed record DigestThread(string Key, string ConnectionAlias, string Subject, bool NeedsYou,
    DateTimeOffset LatestActivityUtc, string ContentHash, string Summary);

/// <summary>A model-proposed topic and the keys of the threads in it, in display order.</summary>
internal sealed record DigestTopic(string Title, IReadOnlyList<string> ThreadKeys);

/// <summary>Who a generated action item is asked of, as stated in its thread.</summary>
internal enum ActionItemAssignee { Unknown, Me, Other }

/// <summary>The owner's Taylor OS-only mark on an action item.</summary>
internal enum ActionItemState { Open, Done, Dismissed }

/// <summary>
/// A validated action item from one digest thread (#167). It's a suggestion only. <paramref name="Due"/> is set only
/// when the thread's messages state the date. <paramref name="Key"/> is stable for the same action in the same thread.
/// </summary>
internal sealed record DigestActionItem(string Key, string ThreadKey, string Action, ActionItemAssignee AskedOf, DateOnly? Due)
{
    /// <summary>A hash of the thread key and the case- and whitespace-normalized action.</summary>
    public static string KeyFor(string threadKey, string action)
    {
        var normalized = string.Join(' ', action.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"message-action.v1\n{threadKey}\n{normalized}")));
    }
}

/// <summary>
/// An owner's validated digest, with the model and prompt version that produced it. <paramref name="OmittedThreads"/>
/// counts qualifying threads left out to keep the prompt bounded.
/// </summary>
internal sealed record MessageDigest(Guid JobId, string Model, string PromptVersion, DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<DigestTopic> Topics, IReadOnlyList<DigestThread> Threads, int OmittedThreads = 0)
{
    /// <summary>Action items from the digest's threads, in each thread's reply order.</summary>
    public IReadOnlyList<DigestActionItem> ActionItems { get; init; } = [];
}

internal interface IMessageDigestStore
{
    /// <summary>Reads the owner's last good digest, or null when none was saved.</summary>
    Task<MessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct);

    /// <summary>
    /// Replaces the owner's digest while <paramref name="lease"/> still holds its job. Threads outside the new digest are
    /// removed, so saving the same job's digest again leaves one copy.
    /// </summary>
    Task SaveAsync(JobLease lease, MessageDigest digest, CancellationToken ct);

    /// <summary>The owner's done and dismissed marks by item key. Open items have none.</summary>
    Task<IReadOnlyDictionary<string, ActionItemState>> ReadActionItemStatesAsync(Guid ownerId, CancellationToken ct);

    /// <summary>
    /// Marks one of the owner's current action items. It changes Taylor OS state only. False when the owner's digest has
    /// no item with that key.
    /// </summary>
    Task<bool> SetActionItemStateAsync(Guid ownerId, string itemKey, ActionItemState state, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Owner-scoped storage for the Messages digest. Generated text is protected at rest.</summary>
internal sealed class MessageDigestStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache) : IMessageDigestStore
{
    public async Task<MessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        // The record and its thread rows come from one snapshot, so a concurrent save is never seen half-applied.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var record = await db.MessageDigests.AsNoTracking().SingleOrDefaultAsync(ct);
        if (record is null)
        {
            return null;
        }

        var rows = await db.MessageDigestThreads.AsNoTracking().OrderBy(t => t.ThreadKey).ToListAsync(ct);
        var itemRows = await db.MessageActionItems.AsNoTracking().OrderBy(i => i.ThreadKey).ThenBy(i => i.Ordinal).ToListAsync(ct);
        await transaction.CommitAsync(ct);

        var threads = new List<DigestThread>();
        foreach (var row in rows)
        {
            // A thread whose text can't be decrypted (for example after a key ring change) is left out.
            if (ProtectedCache.TryUnprotect(cache.ForMessageDigest(ownerId, "subject", row.ThreadKey), row.Subject, out var subject)
                && ProtectedCache.TryUnprotect(cache.ForMessageDigest(ownerId, "summary", row.ThreadKey), row.Summary, out var summary))
            {
                threads.Add(new DigestThread(row.ThreadKey, row.ConnectionAlias, subject!, row.NeedsYou, row.LatestActivityUtc,
                    row.ContentHash, summary!));
            }
        }

        if (!ProtectedCache.TryUnprotect(cache.ForMessageDigest(ownerId, "topics"), record.Topics, out var json))
        {
            return null;
        }

        // Threads removed with their connection drop out of their topic; a topic left empty is not shown.
        var present = threads.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var topics = (JsonSerializer.Deserialize<StoredTopic[]>(json!) ?? [])
            .Select(topic => new DigestTopic(topic.Title, topic.Keys.Where(present.Contains).ToArray()))
            .Where(topic => topic.ThreadKeys.Count > 0)
            .ToArray();
        var items = new List<DigestActionItem>();
        foreach (var row in itemRows.Where(row => present.Contains(row.ThreadKey)))
        {
            // As with threads, an item whose text can't be decrypted is left out.
            if (ProtectedCache.TryUnprotect(cache.ForMessageDigest(ownerId, "action", row.ItemKey), row.Action, out var action))
            {
                items.Add(new DigestActionItem(row.ItemKey, row.ThreadKey, action!, ParseAssignee(row.AskedOf), row.DueDate));
            }
        }

        return new MessageDigest(record.JobId, record.Model, record.PromptVersion, record.GeneratedAtUtc, topics, threads,
            record.OmittedThreads) { ActionItems = items };
    }

    public async Task SaveAsync(JobLease lease, MessageDigest digest, CancellationToken ct)
    {
        var ownerId = lease.OwnerId;
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("The digest job lost its lease or was cancelled.");
        }

        // A connection removed while Copilot ran takes its threads with it.
        var aliases = digest.Threads.Select(t => t.ConnectionAlias).Distinct(StringComparer.Ordinal).ToArray();
        var connected = (await db.MailboxAccounts.Where(a => aliases.Contains(a.Alias)).Select(a => a.Alias).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var threads = digest.Threads.Where(t => connected.Contains(t.ConnectionAlias))
            .ToDictionary(t => t.Key, StringComparer.Ordinal);

        var existing = await db.MessageDigestThreads.ToListAsync(ct);
        db.MessageDigestThreads.RemoveRange(existing.Where(row => !threads.ContainsKey(row.ThreadKey)));
        var rows = existing.ToDictionary(row => row.ThreadKey, StringComparer.Ordinal);
        foreach (var thread in threads.Values)
        {
            if (!rows.TryGetValue(thread.Key, out var row))
            {
                row = new MessageDigestThreadRecord { OwnerId = ownerId, ThreadKey = thread.Key };
                db.MessageDigestThreads.Add(row);
            }

            if (row.ContentHash != thread.ContentHash || row.Model != digest.Model || row.PromptVersion != digest.PromptVersion)
            {
                row.SummarizedAtUtc = digest.GeneratedAtUtc;
            }

            row.ConnectionAlias = thread.ConnectionAlias;
            row.ContentHash = thread.ContentHash;
            row.Model = digest.Model;
            row.PromptVersion = digest.PromptVersion;
            row.Subject = cache.ForMessageDigest(ownerId, "subject", thread.Key).Protect(thread.Subject);
            row.Summary = cache.ForMessageDigest(ownerId, "summary", thread.Key).Protect(thread.Summary);
            row.NeedsYou = thread.NeedsYou;
            row.LatestActivityUtc = thread.LatestActivityUtc;
        }

        var topics = digest.Topics
            .Select(topic => new StoredTopic(topic.Title, topic.ThreadKeys.Where(threads.ContainsKey).ToArray()))
            .Where(topic => topic.Keys.Length > 0).ToArray();
        var record = await db.MessageDigests.SingleOrDefaultAsync(ct);
        if (record is null)
        {
            record = new MessageDigestRecord { OwnerId = ownerId };
            db.MessageDigests.Add(record);
        }

        record.JobId = lease.JobId;
        record.Model = digest.Model;
        record.PromptVersion = digest.PromptVersion;
        record.GeneratedAtUtc = digest.GeneratedAtUtc;
        record.Topics = cache.ForMessageDigest(ownerId, "topics").Protect(JsonSerializer.Serialize(topics));
        record.OmittedThreads = digest.OmittedThreads;
        // Thread rows are saved first so new items have their thread to refer to.
        await db.SaveChangesAsync(ct);

        // Items are replaced with the digest's. An item whose key is kept is updated in place.
        var items = new Dictionary<string, (DigestActionItem Item, int Ordinal)>(StringComparer.Ordinal);
        foreach (var group in digest.ActionItems.Where(item => threads.ContainsKey(item.ThreadKey)).GroupBy(item => item.ThreadKey))
        {
            var ordinal = 0;
            foreach (var item in group)
            {
                items.TryAdd(item.Key, (item, ordinal++));
            }
        }

        var existingItems = await db.MessageActionItems.ToListAsync(ct);
        db.MessageActionItems.RemoveRange(existingItems.Where(row => !items.ContainsKey(row.ItemKey)));
        var itemRows = existingItems.ToDictionary(row => row.ItemKey, StringComparer.Ordinal);
        foreach (var (item, ordinal) in items.Values)
        {
            if (!itemRows.TryGetValue(item.Key, out var row))
            {
                row = new MessageActionItemRecord { OwnerId = ownerId, ItemKey = item.Key };
                db.MessageActionItems.Add(row);
            }

            row.ThreadKey = item.ThreadKey;
            row.Action = cache.ForMessageDigest(ownerId, "action", item.Key).Protect(item.Action);
            row.AskedOf = FormatAssignee(item.AskedOf);
            row.DueDate = item.Due;
            row.Ordinal = ordinal;
        }

        // A mark on an item this refresh left out is kept for a while, in case the item comes back, then forgotten.
        var marks = await db.MessageActionItemStates.ToListAsync(ct);
        db.MessageActionItemStates.RemoveRange(marks.Where(mark => !KeepMark(mark, items.ContainsKey(mark.ItemKey), digest.GeneratedAtUtc)));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>How long a done or dismissed mark outlives its item, counted from the first refresh that left it out.</summary>
    internal static readonly TimeSpan StateRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Tracks whether <paramref name="mark"/>'s item is in a refresh made at <paramref name="at"/>. False when the item has
    /// been missing for longer than <see cref="StateRetention"/> and the mark should be forgotten.
    /// </summary>
    internal static bool KeepMark(MessageActionItemStateRecord mark, bool present, DateTimeOffset at)
    {
        if (present)
        {
            mark.MissingSinceUtc = null;
            return true;
        }

        mark.MissingSinceUtc ??= at;
        return at - mark.MissingSinceUtc <= StateRetention;
    }

    public async Task<IReadOnlyDictionary<string, ActionItemState>> ReadActionItemStatesAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var rows = await db.MessageActionItemStates.AsNoTracking().ToListAsync(ct);
        return rows.Select(row => (row.ItemKey, State: ParseState(row.State)))
            .Where(row => row.State != ActionItemState.Open)
            .ToDictionary(row => row.ItemKey, row => row.State, StringComparer.Ordinal);
    }

    public async Task<bool> SetActionItemStateAsync(Guid ownerId, string itemKey, ActionItemState state, DateTimeOffset at,
        CancellationToken ct)
    {
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown action item state.");
        }

        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        // Only an item in the owner's current digest can be marked; another owner's key reads as not found.
        if (!await db.MessageActionItems.AnyAsync(item => item.ItemKey == itemKey, ct))
        {
            return false;
        }

        var row = await db.MessageActionItemStates.SingleOrDefaultAsync(s => s.ItemKey == itemKey, ct);
        if (state == ActionItemState.Open)
        {
            if (row is not null)
            {
                db.MessageActionItemStates.Remove(row);
            }
        }
        else
        {
            if (row is null)
            {
                row = new MessageActionItemStateRecord { OwnerId = ownerId, ItemKey = itemKey };
                db.MessageActionItemStates.Add(row);
            }

            row.State = state == ActionItemState.Done ? "done" : "dismissed";
            row.UpdatedAtUtc = at;
            row.MissingSinceUtc = null;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static ActionItemState ParseState(string value) => value switch
    {
        "done" => ActionItemState.Done,
        "dismissed" => ActionItemState.Dismissed,
        _ => ActionItemState.Open
    };

    private static string FormatAssignee(ActionItemAssignee assignee) => assignee switch
    {
        ActionItemAssignee.Me => "me",
        ActionItemAssignee.Other => "other",
        _ => "unknown"
    };

    private static ActionItemAssignee ParseAssignee(string value) => value switch
    {
        "me" => ActionItemAssignee.Me,
        "other" => ActionItemAssignee.Other,
        _ => ActionItemAssignee.Unknown
    };

    private sealed record StoredTopic(string Title, string[] Keys);
}
