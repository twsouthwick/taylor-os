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

/// <summary>
/// An owner's validated digest, with the model and prompt version that produced it. <paramref name="OmittedThreads"/>
/// counts qualifying threads left out to keep the prompt bounded.
/// </summary>
internal sealed record MessageDigest(Guid JobId, string Model, string PromptVersion, DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<DigestTopic> Topics, IReadOnlyList<DigestThread> Threads, int OmittedThreads = 0);

internal interface IMessageDigestStore
{
    /// <summary>Reads the owner's last good digest, or null when none was saved.</summary>
    Task<MessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct);

    /// <summary>
    /// Replaces the owner's digest while <paramref name="lease"/> still holds its job. Threads outside the new digest are
    /// removed, so saving the same job's digest again leaves one copy.
    /// </summary>
    Task SaveAsync(JobLease lease, MessageDigest digest, CancellationToken ct);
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
        return new MessageDigest(record.JobId, record.Model, record.PromptVersion, record.GeneratedAtUtc, topics, threads,
            record.OmittedThreads);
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
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private sealed record StoredTopic(string Title, string[] Keys);
}
