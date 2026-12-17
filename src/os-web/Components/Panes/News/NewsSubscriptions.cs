using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal enum ImportDisposition { New, Duplicate, Rejected }

internal sealed record ValidatedFeed(string Url, FeedMetadata Metadata);
internal sealed record ImportRow(int Entry, string? Url, string? Group, ImportDisposition Disposition, string Reason,
    ValidatedFeed? Feed = null);

internal sealed record NewsImportPreview(Guid OwnerId, IReadOnlyList<ImportRow> Rows);

internal sealed class NewsSubscriptions(OwnerScopedDbContextFactory contexts, PublicHttpFetcher fetcher)
{
    internal async Task<List<NewsSubscription>> ListAsync(Guid owner, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await db.NewsSubscriptions.AsNoTracking().OrderBy(feed => feed.Group).ThenBy(feed => feed.Title)
            .ThenBy(feed => feed.Id).ToListAsync(ct);
    }

    internal async Task<bool> AddAsync(Guid owner, string url, CancellationToken ct = default)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        if ((await ExistingAsync(owner, [uri.AbsoluteUri], ct)).Contains(uri.AbsoluteUri))
        {
            return false;
        }

        var feed = await ValidateAsync(uri, ct);
        return await InsertAsync(owner, [(feed, null)], ct) == 1;
    }

    internal async Task<NewsImportPreview> PreviewAsync(Guid owner, Stream opml, CancellationToken ct = default)
    {
        var document = await PublicHttpFetcher.ReadBoundedAsync(opml, "The OPML file exceeds 1 MiB.", ct);
        var rows = await PreviewRowsAsync(document, (urls, token) => ExistingAsync(owner, urls, token), ct);
        return new NewsImportPreview(owner, rows);
    }

    internal async Task<IReadOnlyList<ImportRow>> PreviewRowsAsync(byte[] document,
        Func<string[], CancellationToken, Task<HashSet<string>>> existingUrls, CancellationToken ct)
    {
        var entries = FeedXml.ReadOpml(document);
        var rows = new ImportRow[entries.Count];
        var candidates = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            try
            {
                if (string.IsNullOrWhiteSpace(entry.Url))
                {
                    throw new FeedInputException("The outline does not have a feed URL (xmlUrl).");
                }

                var uri = PublicHttpFetcher.ParseUrl(entry.Url, fromOpml: true);
                if (!candidates.TryGetValue(uri.AbsoluteUri, out var matches))
                {
                    candidates.Add(uri.AbsoluteUri, matches = []);
                }
                matches.Add(index);
            }
            catch (FeedInputException ex)
            {
                // Don't reflect untrusted URLs, which may contain credentials, in the preview.
                rows[index] = new ImportRow(index + 1, null, entry.Group, ImportDisposition.Rejected, ex.Message);
            }
        }

        var existing = await existingUrls(candidates.Keys.ToArray(), ct);
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (candidate, token) =>
            {
                var (url, indices) = candidate;
                var first = indices[0];
                var disposition = ImportDisposition.Duplicate;
                var reason = "You already follow this URL.";
                ValidatedFeed? feed = null;
                if (!existing.Contains(url))
                {
                    try
                    {
                        feed = await ValidateAsync(new Uri(url), token);
                        disposition = ImportDisposition.New;
                        reason = "Valid feed, ready to import.";
                    }
                    catch (FeedInputException ex)
                    {
                        disposition = ImportDisposition.Rejected;
                        reason = ex.Message;
                    }
                }

                foreach (var index in indices)
                {
                    var repeated = index != first && disposition == ImportDisposition.New;
                    rows[index] = new ImportRow(index + 1, url, entries[index].Group,
                        repeated ? ImportDisposition.Duplicate : disposition,
                        repeated ? $"Already listed in entry {first + 1}." : reason,
                        index == first ? feed : null);
                }
            });
        return rows;
    }

    internal Task<int> ConfirmAsync(Guid owner, NewsImportPreview preview, CancellationToken ct = default)
    {
        if (preview.OwnerId != owner)
        {
            throw new InvalidOperationException("The OPML preview belongs to a different owner.");
        }

        var feeds = preview.Rows.Where(row => row.Feed is not null).Select(row => (row.Feed!, row.Group)).ToArray();
        return InsertAsync(owner, feeds, ct);
    }

    internal async Task<bool> EditAsync(Guid owner, Guid id, string title, string? group, bool paused,
        CancellationToken ct = default)
    {
        title = title.Trim();
        group = group?.Trim();
        if (title.Length is 0 or > 256 || group?.Length > 256)
        {
            throw new FeedInputException("Enter a name of 1–256 characters and a group of at most 256 characters.");
        }

        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var feed = await db.NewsSubscriptions.SingleOrDefaultAsync(item => item.Id == id, ct);
        if (feed is null)
        {
            return false;
        }
        feed.Title = title;
        feed.Group = string.IsNullOrEmpty(group) ? null : group;
        feed.IsPaused = paused;
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal async Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        // Digests are historical snapshots, not owned children of a subscription.
        return await db.NewsSubscriptions.Where(feed => feed.Id == id).ExecuteDeleteAsync(ct) == 1;
    }

    private async Task<ValidatedFeed> ValidateAsync(Uri uri, CancellationToken ct)
    {
        var (finalUrl, xml) = await fetcher.FetchAsync(uri, ct);
        return new ValidatedFeed(uri.AbsoluteUri, FeedXml.ReadFeed(xml, finalUrl));
    }

    private async Task<HashSet<string>> ExistingAsync(Guid owner, string[] urls, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await ExistingQuery(db, urls).ToHashSetAsync(StringComparer.Ordinal, ct);
    }

    private static IQueryable<string> ExistingQuery(TayOsDbContext db, string[] urls) =>
        db.NewsSubscriptions.Where(feed => urls.Contains(feed.FeedUrl)).Select(feed => feed.FeedUrl);

    private async Task<int> InsertAsync(Guid owner, (ValidatedFeed Feed, string? Group)[] candidates, CancellationToken ct)
    {
        if (candidates.Length == 0)
        {
            return 0;
        }

        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        var existing = await ExistingQuery(db, candidates.Select(candidate => candidate.Feed.Url).ToArray())
            .ToHashSetAsync(StringComparer.Ordinal, ct);
        var newFeeds = candidates.Where(candidate => existing.Add(candidate.Feed.Url))
            .Select(candidate => new NewsSubscription
            {
                OwnerId = owner,
                FeedUrl = candidate.Feed.Url,
                Title = candidate.Feed.Metadata.Title,
                SiteUrl = candidate.Feed.Metadata.SiteUrl,
                Group = candidate.Group
            }).ToArray();
        db.NewsSubscriptions.AddRange(newFeeds);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return newFeeds.Length;
    }
}
