using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.News;

internal sealed record NewsDigestCandidate(string Url, string? Excerpt, SourceArticle Article, DateTimeOffset CoverageUtc);

internal interface INewsGroupedDigestStore
{
    Task<IReadOnlyList<NewsDigestCandidate>> ReadInputsAsync(Guid owner, DateTimeOffset start, DateTimeOffset end,
        string[] excludedFeeds, int limit, CancellationToken ct);
    Task<NewsGroupedDigest?> ReadLatestAsync(Guid owner, CancellationToken ct);
}

internal sealed class NewsGroupedDigestStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache) : INewsGroupedDigestStore
{
    public Task<IReadOnlyList<NewsDigestCandidate>> ReadInputsAsync(Guid owner, DateTimeOffset start, DateTimeOffset end,
        string[] excludedFeeds, int limit, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync<IReadOnlyList<NewsDigestCandidate>>(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            var rows = await (
                from entry in db.NewsEntries.AsNoTracking()
                join feed in db.NewsSubscriptions on entry.SubscriptionId equals feed.Id
                let coverage = entry.PublishedAtUtc ?? entry.ArticlePublishedAtUtc ?? entry.FirstSeenAtUtc
                where !feed.IsPaused && !feed.FeedSignInRequired && !excludedFeeds.Contains(feed.FeedUrl)
                    && !entry.FromPrivateFeed && entry.Url != null && coverage >= start && coverage <= end
                    && (entry.Excerpt != null || (entry.ArticleCredentialOrigin == null && entry.ArticleText != null))
                orderby coverage descending, entry.SubscriptionId, entry.Key
                select new { Entry = entry, Coverage = coverage })
                .Take(limit).ToListAsync(ct);
            return rows.Select(row => new NewsDigestCandidate(row.Entry.Url!, row.Entry.Excerpt, row.Entry.ReadArticle(),
                row.Coverage)).ToArray();
        });

    public Task<NewsGroupedDigest?> ReadLatestAsync(Guid owner, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            var latest = await db.Jobs.AsNoTracking()
                .Where(job => job.Kind == JobKind.DigestNews && job.Status == WorkItemStatus.Completed)
                .OrderByDescending(job => job.Sequence).FirstOrDefaultAsync(ct);
            if (latest is null)
            {
                return null;
            }

            return cache.TryReadJobResult(latest.ToSnapshot(), out var result) && result?.NewsDigest is { } digest
                ? digest
                : throw new PersistenceAccessException(new InvalidDataException("Missing or unreadable News digest result."));
        });
}
