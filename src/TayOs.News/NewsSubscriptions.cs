using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Features;

namespace TayOs.News;

internal sealed class NewsSubscriptions(NewsSubscriptionStore store, FeedSourceBinder binder, NewsOpmlListStore lists,
    ITayOsUser user) : INewsSubscriptionStore
{
    public async Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(CancellationToken ct = default)
    {
        var local = await NewsLocalFeeds.ReadAsync(user, ct);
        var saved = await store.ListAsync(ct, local.Select(source => source.Id).ToArray());
        return [.. saved, .. local.Where(source => !saved.Any(feed => feed.Id == source.Id)).Select(NewsLocalFeeds.Unrefreshed)];
    }

    public async Task<bool> HasSourcesAsync(CancellationToken ct = default) =>
        await store.AnyAsync(ct) || await lists.AnyAsync(ct) || (await NewsLocalFeeds.ReadAsync(user, ct)).Length != 0;

    public async Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(CancellationToken ct)
    {
        var local = await NewsLocalFeeds.ReadAsync(user, ct);
        return await store.ReadDigestAsync(ct, local.Select(source => source.Id).ToArray());
    }

    public async Task<Guid?> AddAsync(string url, CancellationToken ct = default)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        if ((await store.ExistingAsync([uri.AbsoluteUri], ct)).Contains(uri.AbsoluteUri))
        {
            return null;
        }

        var feed = await ValidateAsync(uri, ct);
        var inserted = await store.InsertFeedsAsync([(feed, null)], ct);
        return inserted.Length == 1 ? inserted[0] : null;
    }

    public async Task<NewsImportPreview> PreviewAsync(Stream opml, CancellationToken ct = default)
    {
        var document = await PublicHttpFetcher.ReadBoundedAsync(opml, "The OPML file exceeds 1 MiB.", ct,
            INewsSubscriptionStore.MaxOpmlBytes);
        var rows = await PreviewRowsAsync(document, (urls, token) => store.ExistingAsync(urls, token), ct);
        return new NewsImportPreview(user.Id, rows);
    }

    internal async Task<IReadOnlyList<ImportRow>> PreviewRowsAsync(byte[] document,
        Func<string[], CancellationToken, Task<HashSet<string>>> existingUrls, CancellationToken ct)
    {
        var read = await binder.ReadUploadedOpmlAsync(document, ct);
        var entries = read.Entries?.ToArray() ?? throw new FeedInputException("The OPML file returned no entries.");
        var rows = new ImportRow?[entries.Length];
        var urls = new string?[entries.Length];
        for (var index = 0; index < entries.Length; index++)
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
                    results[url] = (await ValidateAsync(new Uri(url), token), null);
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
        for (var index = 0; index < entries.Length; index++)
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

    public Task<Guid[]> ConfirmAsync(NewsImportPreview preview, CancellationToken ct = default)
    {
        if (preview.OwnerId != user.Id)
        {
            throw new InvalidOperationException("The OPML preview belongs to a different owner.");
        }

        var feeds = preview.Rows.Where(row => row.Feed is not null).Select(row => (row.Feed!, row.Group)).ToArray();
        return store.InsertFeedsAsync(feeds, ct);
    }

    public Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default)
    {
        title = title.Trim();
        group = group?.Trim();
        if (title.Length is 0 or > 256 || group?.Length > 256)
        {
            throw new FeedInputException("Enter a name of 1–256 characters and a group of at most 256 characters.");
        }

        return store.EditAsync(id, version, title, group, paused, ct);
    }

    public Task<bool> RemoveAsync(Guid id, CancellationToken ct = default) => store.RemoveAsync(id, ct);

    public Task<IReadOnlyList<NewsOpmlListView>> ListOpmlAsync(CancellationToken ct = default) => lists.ListAsync(ct);

    public async Task<bool> FollowOpmlAsync(string url, CancellationToken ct = default)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        if (await lists.ExistsAsync(uri.AbsoluteUri, ct))
        {
            return false;
        }

        var source = await binder.PreviewAsync(FeedSourceKind.Opml, uri, ct);
        try
        {
            var response = await source.Features.GetRequiredFeature<IFeedListFeature>().ReadAsync(ct);
            return await lists.InsertAsync(response.CanonicalUrl.AbsoluteUri, response.Metadata ?? response.CanonicalUrl.Host, ct);
        }
        catch (ProviderDisabledException ex)
        {
            throw new FeedInputException(ex.Message);
        }
        finally
        {
            await FeatureHostLifetime.ReleaseAsync(source);
        }
    }

    public Task<bool> UnfollowOpmlAsync(Guid id, CancellationToken ct = default) => lists.RemoveAsync(id, ct);
    public Task<bool> ResumeOpmlAsync(Guid id, CancellationToken ct = default) => lists.ResumeAsync(id, ct);

    private Task<ValidatedFeed> ValidateAsync(Uri uri, CancellationToken ct) =>
        binder.ValidateFeedInputAsync(uri, ct);

}
