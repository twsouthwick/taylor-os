using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Today;

/// <summary>
/// Scrubs saved editions of stories whose source account no longer resolves or that are past their source's maximum cache
/// age. A curation that may summarize a removed story, or that has expired, is dropped with it.
/// </summary>
internal sealed class TodayPaperRetention(IJobStateStore jobs, ILogger<TodayPaperRetention> logger) : IAccountDataRetention
{
    public IQueryable<Guid> Owners(TayOsDbContextBase db) => Editions(jobs.Query(db)).Select(job => job.OwnerId);

    public async Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct)
    {
        var store = user.JobStates;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var cutoffs = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        var changed = false;
        foreach (var job in await Editions(store.Query(db)).ToListAsync(ct))
        {
            TodayPaperSnapshot? snapshot;
            try
            {
                snapshot = store.TryReadResult(job, out var saved) ? saved?.GetSection<TodayPaperSnapshot>(TodayPaperSnapshot.SectionName) : null;
                if (snapshot is null)
                    continue;
                var scrubbed = await ScrubAsync(user, snapshot, now, cutoffs, ct);
                if (ReferenceEquals(scrubbed, snapshot))
                    continue;
                changed |= await store.SetResultAsync(db, job.Id, saved!.WithSection(TodayPaperSnapshot.SectionName, scrubbed), ct);
            }
            catch (JsonException exception)
            {
                logger.LogWarning("A saved Today Paper could not be read for retention ({FailureType}).", exception.GetType().Name);
            }
        }
        if (changed)
            await transaction.CommitAsync(ct);
    }

    /// <summary>The snapshot without stories it may no longer keep, or the same snapshot when nothing changes.</summary>
    internal static async Task<TodayPaperSnapshot> ScrubAsync(ITayOsUser user, TodayPaperSnapshot snapshot, DateTimeOffset now,
        Dictionary<string, DateTimeOffset?> cutoffs, CancellationToken ct)
    {
        foreach (var alias in snapshot.Sections.SelectMany(section => section.Content.Items)
                     .Select(story => story.SourceAccount).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (!cutoffs.ContainsKey(alias))
                cutoffs[alias] = await user.ReadCacheCutoffAsync(alias, now, ct);
        }

        var removed = false;
        var fromSource = false;
        var scrubbed = snapshot.Keep(story =>
        {
            if (story.SourceAccount is { } alias && cutoffs[alias] is { } cutoff && snapshot.PreparedAt < cutoff)
            {
                removed = fromSource = true;
                return null;
            }
            if (story.ExpiresAt is { } expires && expires <= now)
            {
                removed = true;
                return null;
            }
            return story;
        });
        var curationExpired = snapshot.Curation is { ExpiresAt: { } curationExpires } && curationExpires <= now;
        if (!removed && !curationExpired)
            return snapshot;
        return scrubbed with { Curation = fromSource || curationExpired ? null : snapshot.Curation };
    }

    private static IQueryable<JobState> Editions(IQueryable<JobState> jobs) => jobs.Where(job =>
        job.Kind == TodayPaperJobKinds.CurateTodayPaper && job.Status == WorkItemStatus.Completed);
}

internal static class TodayPaperRetentionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTodayPaperRetention() => builder.AddAccountDataRetention<TodayPaperRetention>();
    }
}
