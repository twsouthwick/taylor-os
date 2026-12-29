using System.Collections.Concurrent;

namespace TayOs.News;

/// <summary>
/// Reads a followed OPML list and brings its feeds in line with it: new valid entries are followed under the list,
/// and feeds it added that it no longer names are unfollowed. A failed or partial read changes no feeds.
/// </summary>
internal sealed class NewsOpmlSync(INewsOpmlSyncStore lists, FeedSourceBinder binder)
{
    private const int MaxParallelValidations = 6;

    /// <summary>Returns the IDs of the feeds the list follows after reading it, or none if the read failed.</summary>
    internal async Task<(Guid[] Feeds, string? Error, bool ErrorIsTransient)> SyncAsync(Guid id, JobContext context,
        CancellationToken ct)
    {
        var state = await lists.ReadForSyncAsync(id, ct);
        if (state is null)
        {
            return ([], null, false);
        }

        NewsOpmlSyncResult result;
        try
        {
            var source = await context.User.ReadFeedAsync(id, ct);
            if (source is null)
            {
                return ([], null, false);
            }
            if (source.Features.Get<IFeedListFeature>() is not { } list)
            {
                var message = $"{source.Kind.Label} sources can't be read.";
                await lists.FailAsync(context.Job.Lease, id, message, ct);
                return ([], message, false);
            }
            var read = await list.ReadAsync(ct);
            result = read.Entries is null
                ? NewsOpmlSyncResult.Unchanged(read.StateUpdate)
                : await ResolveAsync(id, state, source.Title, read.StateUpdate, read.Metadata, read.Entries, ct);
        }
        catch (ProviderDisabledException ex)
        {
            await lists.FailAsync(context.Job.Lease, id, ex.Message, ct);
            throw;
        }
        catch (FeedInputException ex)
        {
            await lists.FailAsync(context.Job.Lease, id, ex.Message, ct);
            return ([], ex.Message, ex.IsTransient);
        }

        return (await lists.SaveAsync(context.Job.Lease, id, result, ct), null, false);
    }

    private async Task<NewsOpmlSyncResult> ResolveAsync(Guid id, NewsOpmlSyncState state, string previousTitle, IFeedStateUpdate? update,
        string? title, IReadOnlyCollection<OpmlEntry> entries, CancellationToken ct)
    {
        // Listed URLs follow the upload rules; an entry they reject isn't part of the list.
        var named = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            try
            {
                named.TryAdd(FeedAddress.Parse(entry.Url, fromOpml: true).AbsoluteUri, entry.Group);
            }
            catch (FeedInputException)
            {
            }
        }

        var group = title ?? previousTitle;
        var additions = new ConcurrentBag<NewsOpmlAddition>();
        var pending = 0;
        await Parallel.ForEachAsync(named.Where(pair => !state.EntryUrls.Contains(pair.Key)
                && (!state.FollowedUrls.Contains(pair.Key) || state.MemberFeedUrls.Contains(pair.Key))),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelValidations, CancellationToken = ct },
            async (pair, token) =>
            {
                try
                {
                    var feed = await binder.ValidateFeedAsync(new Uri(pair.Key), token, token => lists.IsActiveAsync(id, token));
                    additions.Add(new(pair.Key, feed, pair.Value ?? group));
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
        return new NewsOpmlSyncResult(update, title, named.Keys, additions, pending);
    }
}
