using System.Collections.Concurrent;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal sealed class NewsSubscriptions(NewsSubscriptionStore store, PublicHttpFetcher fetcher, NewsOpmlListStore lists)
    : INewsSubscriptionStore
{
    public Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default) => store.ListAsync(owner, ct);

    public Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct) => store.ReadDigestAsync(owner, ct);

    public async Task<bool> AddAsync(Guid owner, string url, CancellationToken ct = default)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        if ((await store.ExistingAsync(owner, [uri.AbsoluteUri], ct)).Contains(uri.AbsoluteUri))
        {
            return false;
        }

        var feed = await ValidateAsync(owner, uri, ct);
        return await store.InsertAsync(owner, [(feed, null)], ct) == 1;
    }

    public async Task<NewsImportPreview> PreviewAsync(Guid owner, Stream opml, CancellationToken ct = default)
    {
        var document = await PublicHttpFetcher.ReadBoundedAsync(opml, "The OPML file exceeds 1 MiB.", ct,
            INewsSubscriptionStore.MaxOpmlBytes);
        var rows = await PreviewRowsAsync(owner, document, (urls, token) => store.ExistingAsync(owner, urls, token), ct);
        return new NewsImportPreview(owner, rows);
    }

    internal async Task<IReadOnlyList<ImportRow>> PreviewRowsAsync(Guid owner, byte[] document,
        Func<string[], CancellationToken, Task<HashSet<string>>> existingUrls, CancellationToken ct)
    {
        var entries = FeedXml.ReadOpml(document);
        var rows = new ImportRow?[entries.Count];
        var urls = new string?[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            try
            {
                if (string.IsNullOrWhiteSpace(entry.Url))
                {
                    throw new FeedInputException("The outline does not have a feed URL (xmlUrl).");
                }

                urls[index] = PublicHttpFetcher.ParseUrl(entry.Url, fromOpml: true).AbsoluteUri;
            }
            catch (FeedInputException ex)
            {
                // Don't reflect untrusted URLs, which may contain credentials, in the preview.
                rows[index] = new ImportRow(index + 1, null, entry.Group, ImportDisposition.Rejected, ex.Message);
            }
        }

        var candidates = urls.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var existing = await existingUrls(candidates, ct);
        var results = new ConcurrentDictionary<string, (ValidatedFeed? Feed, string? Error)>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(candidates.Where(url => !existing.Contains(url)),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (url, token) =>
            {
                try
                {
                    results[url] = (await ValidateAsync(owner, new Uri(url), token), null);
                }
                catch (FeedInputException ex)
                {
                    results[url] = (null, ex.Message);
                }
            });

        // A permanent redirect can lead to a feed that's already followed under its new address.
        var redirected = results.Values.Select(result => result.Feed?.Url).OfType<string>()
            .Where(url => !candidates.Contains(url, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        if (redirected.Length != 0)
        {
            existing.UnionWith(await existingUrls(redirected, ct));
        }

        var firstEntryByFeed = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            if (urls[index] is not string url)
            {
                continue;
            }

            var group = entries[index].Group;
            if (existing.Contains(url))
            {
                rows[index] = new ImportRow(index + 1, url, group, ImportDisposition.Duplicate, "You already follow this URL.");
            }
            else if (results[url] is { Feed: null, Error: var error })
            {
                rows[index] = new ImportRow(index + 1, url, group, ImportDisposition.Rejected, error!);
            }
            else if (results[url].Feed is { } feed && existing.Contains(feed.Url))
            {
                rows[index] = new ImportRow(index + 1, url, group, ImportDisposition.Duplicate,
                    "This URL permanently redirects to a feed you already follow.");
            }
            else if (firstEntryByFeed.TryGetValue(results[url].Feed!.Url, out var first))
            {
                rows[index] = new ImportRow(index + 1, url, group, ImportDisposition.Duplicate,
                    $"Already listed in entry {first + 1}.");
            }
            else
            {
                firstEntryByFeed.Add(results[url].Feed!.Url, index);
                rows[index] = new ImportRow(index + 1, url, group, ImportDisposition.New, "Valid feed, ready to import.",
                    results[url].Feed);
            }
        }
        return rows!;
    }

    public Task<int> ConfirmAsync(Guid owner, NewsImportPreview preview, CancellationToken ct = default)
    {
        if (preview.OwnerId != owner)
        {
            throw new InvalidOperationException("The OPML preview belongs to a different owner.");
        }

        var feeds = preview.Rows.Where(row => row.Feed is not null).Select(row => (row.Feed!, row.Group)).ToArray();
        return store.InsertAsync(owner, feeds, ct);
    }

    public Task<NewsEditResult> EditAsync(Guid owner, Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default)
    {
        title = title.Trim();
        group = group?.Trim();
        if (title.Length is 0 or > 256 || group?.Length > 256)
        {
            throw new FeedInputException("Enter a name of 1–256 characters and a group of at most 256 characters.");
        }

        return store.EditAsync(owner, id, version, title, group, paused, ct);
    }

    public Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default) => store.RemoveAsync(owner, id, ct);

    public Task<List<NewsOpmlListView>> ListOpmlAsync(Guid owner, CancellationToken ct = default) => lists.ListAsync(owner, ct);

    public async Task<bool> FollowOpmlAsync(Guid owner, string url, CancellationToken ct = default)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        if (await lists.ExistsAsync(owner, uri.AbsoluteUri, ct))
        {
            return false;
        }

        var (response, title, _) = await NewsOpmlSync.FetchAsync(fetcher, owner, uri, ct);
        var canonical = response.CanonicalUrl.AbsoluteUri;
        return await lists.InsertAsync(owner, canonical, title ?? response.CanonicalUrl.Host, ct);
    }

    public Task<bool> UnfollowOpmlAsync(Guid owner, Guid id, CancellationToken ct = default) => lists.RemoveAsync(owner, id, ct);

    private Task<ValidatedFeed> ValidateAsync(Guid owner, Uri uri, CancellationToken ct) =>
        NewsOpmlSync.ValidateFeedAsync(fetcher, owner, uri, ct);

}
