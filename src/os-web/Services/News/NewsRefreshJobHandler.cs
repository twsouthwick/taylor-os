using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed class NewsRefreshJobHandler(
    INewsRefreshStore store,
    IFeedSourceResolver sources,
    IArticleReader articleReader,
    ILogger<NewsRefreshJobHandler> logger,
    INewsFetchCredentials credentials,
    NewsFetchCancellation cancellation,
    NewsPublisherCatalog publishers,
    INewsPublisherSessions publisherSessions,
    NewsOpmlSync? opmlSync = null) : IJobHandler<NewsRefreshPayload>
{
    internal const int RetainedArticlesPerOwner = NewsRefreshStore.RetainedArticlesPerOwner;

    /// <summary>
    /// Registers the handler with the publisher dependencies it needs, so any host that runs news jobs can resolve it,
    /// whether or not it also hosts the News pane.
    /// </summary>
    internal static void AddServices(IServiceCollection services)
    {
        services.AddOptions<NewsPublishersOptions>();
        services.TryAddScoped<NewsPublisherStore>();
        services.TryAddScoped<INewsPublisherEntries>(sp => sp.GetRequiredService<NewsPublisherStore>());
        services.TryAddScoped<NewsPublisherCatalog>();
        services.TryAddScoped<NewsPublisherSessionStore>();
        services.TryAddScoped<INewsPublisherSessions>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.TryAddScoped<NewsOpmlListStore>();
        services.TryAddScoped<INewsOpmlSyncStore>(sp => sp.GetRequiredService<NewsOpmlListStore>());
        services.TryAddScoped<NewsOpmlSync>();
        services.TryAddScoped<FeedSourceBinder>();
        services.TryAddScoped<IUserFeeds, FeedSourceResolver>();
        services.TryAddScoped<IFeedSourceResolver>(sp => sp.GetRequiredService<IUserFeeds>());
        services.TryAddScoped<IJobHandler<NewsRefreshPayload>, NewsRefreshJobHandler>();
    }

    public async Task<JobOutcome> RunAsync(NewsRefreshPayload payload, JobExecution execution, CancellationToken ct)
    {
        var result = new JobResult([], [], 0, 0);
        var changed = 0;
        var retry = false;
        try
        {
            // Expire lapsed sessions even when no article needs them, so consent and saved text don't outlive them.
            await publisherSessions.ExpireDueAsync(ct);
            var ids = payload.SubscriptionIds;
            var lists = opmlSync is null ? [] : payload.OpmlListIds ?? [];
            if (lists.Length != 0)
            {
                // Read the lists first so feeds they add are refreshed in this run and feeds they drop are skipped.
                var listed = new List<Guid>();
                foreach (var list in lists)
                {
                    var (feeds, error, transient) = await opmlSync!.SyncAsync(list, execution, ct);
                    listed.AddRange(feeds);
                    retry |= transient;
                    result = error is null
                        ? result with { SuccessfulSteps = result.SuccessfulSteps + 1 }
                        : result with { FailedSteps = result.FailedSteps + 1 };
                }
                ids = ids.Concat(listed).Distinct().ToArray();
                await execution.ReportAsync(execution.Checkpoint + 1, Math.Max(execution.Progress, 10),
                    $"Checked {lists.Length} OPML {(lists.Length == 1 ? "list" : "lists")}; {result.FailedSteps} failed.", result, ct);
            }
            for (var index = 0; index < ids.Length; index++)
            {
                var outcome = await RefreshAsync(ids[index], execution, ct);
                if (outcome is not null)
                {
                    if (outcome.Error is null)
                    {
                        changed += outcome.Changed;
                        result = result with { SuccessfulSteps = result.SuccessfulSteps + 1 };
                    }
                    else
                    {
                        retry |= outcome.ErrorIsTransient;
                        result = result with { FailedSteps = result.FailedSteps + 1 };
                    }
                }

                await execution.ReportAsync(execution.Checkpoint + 1,
                    Math.Max(execution.Progress, (int)((index + 1L) * 90 / ids.Length)),
                    $"Checked {index + 1} of {ids.Length} feeds; {result.FailedSteps} failed.", result, ct);
            }
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            logger.LogWarning("News job {JobId} hit a temporary database failure: {ExceptionType}.", execution.Id, ex.GetType().Name);
            throw new TransientJobException("Could not save refreshed news.", "database_unavailable");
        }

        if (retry)
        {
            throw new TransientJobException("Some news sources were temporarily unavailable. See News for source errors.", "news_unavailable");
        }

        var message = (result.FailedSteps, result.SuccessfulSteps, changed) switch
        {
            (1, _, _) => "One news source failed. See News for details.",
            (> 1, _, _) => $"{result.FailedSteps} news sources failed. See News for details.",
            (_, 0, _) => "No active feeds to refresh.",
            (_, _, 0) => "No new or updated news.",
            (_, _, 1) => "1 new or updated news entry.",
            _ => $"{changed} new or updated news entries."
        };
        return new JobOutcome(result, message);
    }

    private async Task<NewsRefreshOutcome?> RefreshAsync(Guid id, JobExecution execution, CancellationToken ct)
    {
        using var active = cancellation.Track(execution.OwnerId, id, ct);
        try
        {
            return await RefreshCoreAsync(id, execution, active.Source.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && active.Source.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<NewsRefreshOutcome?> RefreshCoreAsync(Guid id, JobExecution execution, CancellationToken ct)
    {
        var previous = await store.ReadAsync(id, ct);
        if (previous is null || previous.FeedSignInRequired)
        {
            return null;
        }

        // A crash between saving the feed and reporting progress must not repeat a committed success.
        if (previous.LastRefreshExecutionId == execution.ExecutionId
            && (previous.RefreshError is null || (!previous.RefreshErrorIsTransient && previous.LastRefreshJobId == execution.Id)))
        {
            return new NewsRefreshOutcome(previous.LastRefreshChangedEntries, previous.RefreshError, previous.RefreshErrorIsTransient);
        }

        FeedRead<FeedItem, FeedMetadata>? response = null;
        FeedInputException? error = null;
        var feedSignInRequired = false;
        var feedOrigin = previous.FeedAccess?.Origin;
        try
        {
            var source = await sources.GetAsync(id, ct);
            if (source is null || source.Features.Get<PausedFeedSource>() is not null)
            {
                return null;
            }
            if (source.Features.Get<IFeedEntriesFeature>() is { } entries)
            {
                response = await entries.ReadAsync(ct);
            }
            else if (feedOrigin is not null)
            {
                // A feed that needs a credential has no entries feature until its credential can be read.
                feedSignInRequired = true;
                error = new FeedInputException(NewsCredentialStore.SignInReason);
            }
            else
            {
                error = new FeedInputException($"{source.Kind.Label} sources can't be read.");
            }
        }
        catch (FeedInputException ex) when (ex.Status is 401 or 403)
        {
            feedSignInRequired = true;
            error = new FeedInputException(NewsCredentialStore.SignInReason);
        }
        catch (FeedInputException ex)
        {
            error = ex;
        }

        // Resolve publishers per feed, inside its tracked scope: a sign-in or publisher change cancels the tracked
        // fetch, and the next feed then sees the change instead of a set read once for the whole job.
        var supported = await publishers.ForCurrentUserAsync(ct);
        var signedIn = new PublisherReads(supported, publisherSessions, articleReader);
        var (articles, expiredOrigin) = error is null
            ? await ReadArticlesAsync(id, response?.Entries, previous, supported, signedIn, ct) : (null, null);
        var fromInternalFeed = response?.FromInternalFeed == true;
        var access = previous.CredentialRevision != Guid.Empty || feedSignInRequired || fromInternalFeed
            ? new NewsRefreshAccess(previous.CredentialRevision, feedSignInRequired, feedOrigin, expiredOrigin, fromInternalFeed) : null;
        return await store.SaveAsync(execution.Lease, execution.ExecutionId, id, response?.StateUpdate,
            response?.Entries, articles, error?.Message, error?.IsTransient ?? false, ct, access, signedIn.Expired);
    }

    private async Task<(IReadOnlyDictionary<string, SourceArticle> Articles, string? ExpiredOrigin)> ReadArticlesAsync(
        Guid subscription, IReadOnlyCollection<FeedItem>? items, NewsRefreshState state, NewsPublisherSet supported,
        PublisherReads signedIn, CancellationToken ct)
    {
        var candidates = await store.ReadCandidatesAsync(subscription, items, ct);
        if (state.ArticleAccess is { } access)
        {
            var results = new Dictionary<string, SourceArticle>();
            var blocked = access.Status != NewsCredentialStatus.Connected;
            string? expired = null;
            foreach (var candidate in candidates)
            {
                if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out var uri)
                    || uri.GetLeftPart(UriPartial.Authority) != access.Origin)
                {
                    results[candidate.Key] = await signedIn.ReadAsync(candidate, ct);
                    continue;
                }

                NewsCredentialInput? input = null;
                if (!blocked)
                {
                    input = await credentials.ReadForFetchAsync(subscription, state.CredentialRevision,
                        NewsCredentialUse.Article, access.Origin, ct);
                }
                var article = input is null
                    ? new SourceArticle(ArticleAvailability.SignInRequired,
                        access.Status == NewsCredentialStatus.Revoked ? NewsCredentialStore.RevokedReason : NewsCredentialStore.SignInReason, null)
                    : await articleReader.ReadAsync(candidate.Url, candidate.Excerpt,
                        RequestCredential(subscription, state.CredentialRevision, NewsCredentialUse.Article, access.Origin, input), ct);
                if (!blocked && article.Availability == ArticleAvailability.SignInRequired)
                {
                    blocked = true;
                    expired = access.Origin;
                }
                results[candidate.Key] = article with { CredentialOrigin = access.Origin };
            }
            return (results, expired);
        }

        var articles = new ConcurrentDictionary<string, SourceArticle>();
        // Signed-in publisher reads run one at a time so a sign-in failure stops further use of that session.
        foreach (var candidate in candidates.Where(candidate => supported.FindForUrl(candidate.Url) is not null))
        {
            articles[candidate.Key] = await signedIn.ReadAsync(candidate, ct);
        }
        await Parallel.ForEachAsync(candidates.Where(candidate => supported.FindForUrl(candidate.Url) is null), new ParallelOptions
        {
            MaxDegreeOfParallelism = PublicHttpFetcher.MaxConcurrent,
            CancellationToken = ct
        }, async (candidate, token) =>
        {
            articles[candidate.Key] = await articleReader.ReadAsync(candidate.Url, candidate.Excerpt, token);
        });
        return (articles, null);
    }

    private NewsRequestCredential RequestCredential(Guid subscription, Guid revision, NewsCredentialUse use,
        string origin, NewsCredentialInput input) => new(origin, input,
        ct => credentials.IsCurrentAsync(subscription, revision, use, origin, ct));

    /// <summary>
    /// Reads articles on supported publishers with the owner's signed-in session, if any. A sign-in failure is a
    /// hard stop: the session is not used again in this run and is expired when the run's results are saved. Every
    /// result carries the session it was read under, so it's discarded if the owner signs out or in again meanwhile.
    /// </summary>
    private sealed class PublisherReads(NewsPublisherSet publishers, INewsPublisherSessions sessions,
        IArticleReader reader)
    {
        private readonly Dictionary<string, NewsPublisherFetchSession?> _sessions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> _expired = new(StringComparer.Ordinal);

        internal IReadOnlyCollection<PublisherSessionFence>? Expired => _expired.Count == 0 ? null
            : _expired.Select(pair => new PublisherSessionFence(pair.Key, pair.Value)).ToArray();

        internal async Task<SourceArticle> ReadAsync(ArticleCandidate candidate, CancellationToken ct)
        {
            if (publishers.FindForUrl(candidate.Url) is not { } publisher)
            {
                return await reader.ReadAsync(candidate.Url, candidate.Excerpt, ct);
            }
            if (!_sessions.TryGetValue(publisher.Id, out var session))
            {
                session = await sessions.ReadForFetchAsync(publisher.Id, publisher.Origin, ct);
                _sessions[publisher.Id] = session;
                if (session is { Cookies.Count: 0 })
                {
                    _expired[publisher.Id] = session.Revision;
                }
            }
            if (session is null)
            {
                // Not signed in: read it like any public article. Paywalled pages report sign-in required.
                return await reader.ReadAsync(candidate.Url, candidate.Excerpt, ct) with
                {
                    Fence = new PublisherSessionFence(publisher.Id, null)
                };
            }
            var fence = new PublisherSessionFence(publisher.Id, session.Revision);
            if (_expired.ContainsKey(publisher.Id))
            {
                return new SourceArticle(ArticleAvailability.SignInRequired, NewsPublisherSessionStore.SignInReason, null,
                    CredentialOrigin: publisher.Origin, PublisherId: publisher.Id, Fence: fence);
            }

            var revision = session.Revision;
            var credential = NewsRequestCredential.ForSession(publisher.Origin, session.Cookies,
                token => sessions.IsCurrentAsync(publisher.Id, revision, token));
            var article = await reader.ReadAsync(candidate.Url, candidate.Excerpt, credential, ct);
            if (article.Availability == ArticleAvailability.SignInRequired)
            {
                _expired[publisher.Id] = revision;
                article = article with { Reason = NewsPublisherSessionStore.SignInReason };
            }
            return article with { CredentialOrigin = publisher.Origin, PublisherId = publisher.Id, Fence = fence };
        }
    }
}
