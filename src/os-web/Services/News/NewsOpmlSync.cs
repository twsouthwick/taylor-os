using System.Collections.Concurrent;
using System.Security.Cryptography;
using TayOs.Data;

namespace TayOs.Services.News;

/// <summary>
/// Reads a followed OPML list and brings its feeds in line with it: new valid entries are followed under the list,
/// and feeds it added that it no longer names are unfollowed. A failed or partial read changes no feeds.
/// </summary>
internal sealed class NewsOpmlSync(INewsOpmlSyncStore lists, PublicHttpFetcher fetcher)
{
    private const int MaxParallelValidations = 6;

    /// <summary>Fetches a list document by URL and checks it the same way as an uploaded OPML file.</summary>
    internal static async Task<(FeedResponse Response, string? Title, IReadOnlyList<OpmlEntry> Entries)> FetchAsync(
        PublicHttpFetcher fetcher, Guid owner, Uri url, CancellationToken ct, FeedValidators? validators = null)
    {
        var response = await fetcher.FetchSubscriptionAsync(owner, url, ct, validators);
        if (response.NotModified)
        {
            return (response, null, []);
        }
        if (response.Partial)
        {
            throw new FeedInputException("The OPML response was incomplete.");
        }
        var (title, entries) = FeedXml.ReadOpmlDocument(response.Body, response.Charset);
        return (response, title, entries);
    }

    internal static async Task<ValidatedFeed> ValidateFeedAsync(PublicHttpFetcher fetcher, Guid owner, Uri uri, CancellationToken ct)
    {
        var response = await fetcher.FetchSubscriptionAsync(owner, uri, ct);
        if (response.Partial)
        {
            throw new FeedInputException("The feed response was incomplete.");
        }
        return new ValidatedFeed(response.CanonicalUrl.AbsoluteUri,
            FeedXml.ReadFeed(response.Body, response.FinalUrl, response.Charset));
    }

    /// <summary>Returns the IDs of the feeds the list follows after reading it, or none if the read failed.</summary>
    internal async Task<(Guid[] Feeds, string? Error, bool ErrorIsTransient)> SyncAsync(Guid id, JobExecution execution,
        CancellationToken ct)
    {
        var owner = execution.OwnerId;
        var state = await lists.ReadForSyncAsync(owner, id, ct);
        if (state is null)
        {
            return ([], null, false);
        }

        NewsOpmlSyncResult result;
        try
        {
            var validators = state.ValidatorUrl is { } validatorUrl && state.DocumentHash is not null
                ? new FeedValidators(validatorUrl, state.ETag, state.LastModified) : null;
            var (response, title, entries) = await FetchAsync(fetcher, owner, PublicHttpFetcher.ParseUrl(state.Url), ct, validators);
            var hash = response.NotModified ? null : Convert.ToHexString(SHA256.HashData(response.Body));
            result = response.NotModified || hash == state.DocumentHash
                ? NewsOpmlSyncResult.Unchanged(response.Validators)
                : await ResolveAsync(owner, state, response.Validators, hash!, title, entries, ct);
        }
        catch (FeedInputException ex)
        {
            await lists.FailAsync(execution.Lease, id, ex.Message, ct);
            return ([], ex.Message, ex.IsTransient);
        }

        return (await lists.SaveAsync(execution.Lease, id, result, ct), null, false);
    }

    private async Task<NewsOpmlSyncResult> ResolveAsync(Guid owner, NewsOpmlSyncState state, FeedValidators validators,
        string hash, string? title, IReadOnlyList<OpmlEntry> entries, CancellationToken ct)
    {
        // Listed URLs follow the upload rules; an entry they reject isn't part of the list.
        var named = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            try
            {
                named.TryAdd(PublicHttpFetcher.ParseUrl(entry.Url, fromOpml: true).AbsoluteUri, entry.Group);
            }
            catch (FeedInputException)
            {
            }
        }

        var group = title ?? state.Title;
        var additions = new ConcurrentBag<NewsOpmlAddition>();
        var pending = 0;
        await Parallel.ForEachAsync(named.Where(pair => !state.EntryUrls.Contains(pair.Key)
                && (!state.FollowedUrls.Contains(pair.Key) || state.MemberFeedUrls.Contains(pair.Key))),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelValidations, CancellationToken = ct },
            async (pair, token) =>
            {
                try
                {
                    additions.Add(new(pair.Key, await ValidateFeedAsync(fetcher, owner, new Uri(pair.Key), token), pair.Value ?? group));
                }
                catch (FeedInputException ex) when (ex.IsTransient)
                {
                    Interlocked.Increment(ref pending);
                }
                catch (FeedInputException)
                {
                    // Not a usable feed; checked again only when the list changes.
                }
            });
        return new NewsOpmlSyncResult(validators, hash, title, named.Keys, additions, pending);
    }
}
