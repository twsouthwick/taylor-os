using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

/// <summary>A publisher the owner added to their supported sign-in list. Its values are already validated.</summary>
/// <param name="NavigationOrigins">Other HTTPS origins the sign-in window may navigate to, excluding <paramref name="Origin"/>.</param>
internal sealed record NewsPublisherEntry(string Id, string Name, string Origin, string SignInUrl,
    IReadOnlyList<string> NavigationOrigins);

internal enum NewsPublisherChange { Saved, Missing, DuplicateOrigin, Limit }

internal interface INewsPublisherEntries
{
    Task<List<NewsPublisherEntry>> ListAsync(Guid owner, CancellationToken ct);
    Task<NewsPublisherChange> AddAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct);
    Task<NewsPublisherChange> UpdateAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct);
    Task<bool> RemoveAsync(Guid owner, string publisherId, CancellationToken ct);
}

/// <summary>
/// Owner-scoped publishers added at runtime. Callers validate entries with the same rules as configured publishers
/// before saving them. Removing a publisher, or moving it to another origin, deletes the owner's saved session for it
/// and returns its articles to the feed excerpt.
/// </summary>
internal sealed class NewsPublisherStore(OwnerScopedDbContextFactory contexts, TimeProvider time) : INewsPublisherEntries
{
    internal const int MaxPublishers = 25;
    internal const string RemovedReason = "The publisher was removed from your supported list. Showing the feed excerpt.";

    public Task<List<NewsPublisherEntry>> ListAsync(Guid owner, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            var rows = await db.NewsPublishers.AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.PublisherId)
                .ToListAsync(ct);
            return rows.Select(row => new NewsPublisherEntry(row.PublisherId, row.Name, row.Origin, row.SignInUrl,
                row.NavigationOrigins)).ToList();
        });

    public Task<NewsPublisherChange> AddAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
        {
            if (await db.NewsPublishers.AnyAsync(row => row.Origin == entry.Origin, ct))
            {
                return NewsPublisherChange.DuplicateOrigin;
            }
            if (await db.NewsPublishers.CountAsync(ct) >= MaxPublishers)
            {
                return NewsPublisherChange.Limit;
            }
            var record = new NewsPublisherRecord
            {
                OwnerId = owner, PublisherId = entry.Id, Name = entry.Name, Origin = entry.Origin, SignInUrl = entry.SignInUrl
            };
            Apply(record, entry);
            db.NewsPublishers.Add(record);
            return NewsPublisherChange.Saved;
        }, ct);

    public Task<NewsPublisherChange> UpdateAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
        {
            var record = await db.NewsPublishers.SingleOrDefaultAsync(row => row.PublisherId == entry.Id, ct);
            if (record is null)
            {
                return NewsPublisherChange.Missing;
            }
            if (record.Origin != entry.Origin)
            {
                if (await db.NewsPublishers.AnyAsync(row => row.PublisherId != entry.Id && row.Origin == entry.Origin, ct))
                {
                    return NewsPublisherChange.DuplicateOrigin;
                }
                // The saved session belongs to the old origin, so it can't be used for the new one.
                await RemoveSessionAsync(db, entry.Id, ct);
            }
            Apply(record, entry);
            return NewsPublisherChange.Saved;
        }, ct);

    public async Task<bool> RemoveAsync(Guid owner, string publisherId, CancellationToken ct) =>
        await ChangeAsync(owner, async db =>
        {
            var record = await db.NewsPublishers.SingleOrDefaultAsync(row => row.PublisherId == publisherId, ct);
            if (record is null)
            {
                return NewsPublisherChange.Missing;
            }
            db.NewsPublishers.Remove(record);
            await RemoveSessionAsync(db, publisherId, ct);
            return NewsPublisherChange.Saved;
        }, ct) == NewsPublisherChange.Saved;

    /// <summary>Whether the owner's runtime publisher still exists at this origin. Call it under the owner lock.</summary>
    internal static Task<bool> ExistsAsync(TayOsDbContext db, string publisherId, string origin, CancellationToken ct) =>
        db.NewsPublishers.AnyAsync(row => row.PublisherId == publisherId && row.Origin == origin, ct);

    private void Apply(NewsPublisherRecord record, NewsPublisherEntry entry)
    {
        record.Name = entry.Name;
        record.Origin = entry.Origin;
        record.SignInUrl = entry.SignInUrl;
        record.NavigationOrigins = [.. entry.NavigationOrigins];
        record.UpdatedAtUtc = time.GetUtcNow();
    }

    /// <summary>Deletes the owner's saved session for the publisher and returns its articles to the feed excerpt.</summary>
    private static async Task RemoveSessionAsync(TayOsDbContext db, string publisherId, CancellationToken ct)
    {
        await db.NewsPublisherSessions.Where(row => row.PublisherId == publisherId).ExecuteDeleteAsync(ct);
        await db.NewsEntries.Where(row => row.ArticlePublisherId == publisherId).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.ArticleStatus, ArticleAvailability.FeedExcerptOnly)
            .SetProperty(row => row.ArticleReason, RemovedReason)
            .SetProperty(row => row.ArticleText, (string?)null)
            .SetProperty(row => row.ArticleTitle, (string?)null)
            .SetProperty(row => row.ArticleAuthor, (string?)null)
            .SetProperty(row => row.ArticlePublishedAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleRetryAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleCredentialOrigin, (string?)null)
            .SetProperty(row => row.ArticlePublisherId, (string?)null), ct);
    }

    private Task<NewsPublisherChange> ChangeAsync(Guid owner, Func<TayOsDbContext, Task<NewsPublisherChange>> change,
        CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
            var result = await change(db);
            if (result != NewsPublisherChange.Saved)
            {
                return result;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });
}
