using System.Collections.Concurrent;

namespace TayOs.News;

internal sealed class NewsRefreshJobHandler(
    IArticleReader articleReader,
    ILogger<NewsRefreshJobHandler> logger,
    NewsFetchCancellation cancellation,
    ITransientFailureDetector failures) : IJobHandler<NewsRefreshPayload>
{
    internal static void AddServices(IServiceCollection services) =>
        services.TryAddScoped<IJobHandler<NewsRefreshPayload>, NewsRefreshJobHandler>();

    public Task<JobOutcome> RunAsync(NewsRefreshPayload payload, JobContext context, CancellationToken ct)
    {
        var news = UserNews.Of(context.User);
        return new NewsRefresh(news.RefreshStore, articleReader, logger, news.FetchCredentials, cancellation, failures,
            news.OpmlSync, news.PublisherCatalog).RunAsync(payload, context, ct);
    }
}

internal sealed class NewsRefresh(
    INewsRefreshStore store,
    IArticleReader articleReader,
    ILogger<NewsRefreshJobHandler> logger,
    INewsFetchCredentials credentials,
    NewsFetchCancellation cancellation,
    ITransientFailureDetector failures,
    NewsOpmlSync? opmlSync = null,
    NewsPublisherCatalog? publishers = null)
{
    internal async Task<JobOutcome> RunAsync(NewsRefreshPayload payload, JobContext context, CancellationToken ct)
    {
        if (payload.SubscriptionIds is null || payload.OpmlListIds is null)
        {
            throw new JobFailedException("invalid_payload", "The saved News refresh request is incomplete. Start a new refresh.");
        }

        var result = new JobResult([], [], 0, 0);
        var changed = 0;
        var retry = false;
        try
        {
            var supported = publishers is null ? null : await publishers.ForCurrentUserAsync(ct);
            var ids = payload.SubscriptionIds;
            var lists = opmlSync is null ? [] : payload.OpmlListIds;
            if (lists.Length != 0)
            {
                // Read the lists first so feeds they add are refreshed in this run and feeds they drop are skipped.
                var listed = new List<Guid>();
                foreach (var list in lists)
                {
                    var (feeds, error, transient) = await opmlSync!.SyncAsync(list, context, ct);
                    listed.AddRange(feeds);
                    retry |= transient;
                    result = error is null
                        ? result with { SuccessfulSteps = result.SuccessfulSteps + 1 }
                        : result with { FailedSteps = result.FailedSteps + 1 };
                }
                ids = ids.Concat(listed).Distinct().ToArray();
                await context.ReportAsync(context.Checkpoint + 1, Math.Max(context.Progress, 10),
                    $"Checked {lists.Length} OPML {(lists.Length == 1 ? "list" : "lists")}; {result.FailedSteps} failed.", result, ct);
            }
            for (var index = 0; index < ids.Length; index++)
            {
                var outcome = await RefreshAsync(ids[index], context, supported, ct);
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

                await context.ReportAsync(context.Checkpoint + 1,
                    Math.Max(context.Progress, (int)((index + 1L) * 90 / ids.Length)),
                    $"Checked {index + 1} of {ids.Length} feeds; {result.FailedSteps} failed.", result, ct);
            }
        }
        catch (Exception ex) when (failures.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            logger.LogWarning("News job {JobId} hit a temporary database failure: {ExceptionType}.", context.Job.Id, ex.GetType().Name);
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

    private async Task<NewsRefreshOutcome?> RefreshAsync(Guid id, JobContext context, NewsPublisherSet? supported,
        CancellationToken ct)
    {
        using var active = cancellation.Track(context.User.Id, id, ct);
        try
        {
            return await RefreshCoreAsync(id, context, supported, active.Source.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && active.Source.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<NewsRefreshOutcome?> RefreshCoreAsync(Guid id, JobContext context, NewsPublisherSet? supported,
        CancellationToken ct)
    {
        var previous = await store.ReadAsync(id, ct);
        if (previous is null)
        {
            // Only provider-contributed sources already bound in this job scope need local reauthorization.
            return context.User.Feed(id) is { } local && NewsLocalFeeds.IsLocal(local)
                ? await store.RefreshLocalAsync(Fence(context), id, ct) : null;
        }
        if (previous.FeedSignInRequired)
        {
            return null;
        }

        // A crash between saving the feed and reporting progress must not repeat a committed success.
        if (previous.LastRefreshExecutionId == context.Job.ExecutionId
            && (previous.RefreshError is null || (!previous.RefreshErrorIsTransient && previous.LastRefreshJobId == context.Job.Id)))
        {
            return new NewsRefreshOutcome(previous.LastRefreshChangedEntries, previous.RefreshError, previous.RefreshErrorIsTransient);
        }

        FeedRead<FeedItem, FeedMetadata>? response = null;
        IntegrationProvider? articleProvider = null;
        FeedInputException? error = null;
        var feedSignInRequired = false;
        var feedOrigin = previous.FeedAccess?.Origin;
        var revision = previous.CredentialRevision;
        try
        {
            // Rebinds the user's sources first if they changed, such as when a list just followed this feed.
            var source = await context.User.ReadFeedAsync(id, ct);
            if (source?.Features.Get<NewsFeedBinding>() is { } stale && stale.CredentialRevision != previous.CredentialRevision
                && context.User.Features.Get<UserFeedEntries>() is { } entries)
            {
                // The feed was reconnected after its entry was bound, possibly on another instance whose change hasn't
                // reached this scope's token yet.
                await entries.ReloadAsync(ct);
                source = context.User.Feed(id);
            }
            // Fence the save against the revision the source was actually bound with.
            revision = source?.Features.Get<NewsFeedBinding>()?.CredentialRevision ?? revision;
            if (source is null || source.Features.Get<PausedFeedSource>() is not null)
            {
                return null;
            }
            if (source.Features.Get<IFeedEntriesFeature>() is { } read)
            {
                response = await read.ReadAsync(ct);
                articleProvider = read.Provider;
            }
            else if (source.Features.Get<FeedSignInRequired>() is not null)
            {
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

        var (articles, expiredOrigin) = error is null
            ? await ReadArticlesAsync(id, response?.Entries, previous, supported, context.User.Providers, articleProvider, ct)
            : (null, null);
        var fromInternalFeed = response?.FromInternalFeed == true;
        var access = revision != Guid.Empty || feedSignInRequired || fromInternalFeed
            ? new NewsRefreshAccess(revision, feedSignInRequired, feedOrigin, expiredOrigin, fromInternalFeed) : null;
        return await store.SaveAsync(Fence(context), id, new NewsRefreshSave(response?.StateUpdate,
            response?.Entries, articles, error?.Message, error?.IsTransient ?? false, access), ct);
    }

    private async Task<(IReadOnlyDictionary<string, SourceArticle> Articles, string? ExpiredOrigin)> ReadArticlesAsync(
        Guid subscription, IReadOnlyCollection<FeedItem>? items, NewsRefreshState state, NewsPublisherSet? supported,
        IUserProviders providers, IntegrationProvider? provider, CancellationToken ct)
    {
        async Task<SourceArticle> ReadArticleAsync(NewsArticleCandidate candidate, NewsRequestCredential? credential, CancellationToken token)
        {
            if (await store.ReadAsync(subscription, token) is not { FeedSignInRequired: false } current
                || current.CredentialRevision != state.CredentialRevision)
                return Excerpt(candidate, "This source is no longer active.");
            if (provider is not null)
                await providers.RequireEnabledAsync(provider, token);
            return credential is null
                ? await articleReader.ReadAsync(candidate.Url, candidate.Excerpt, token)
                : await articleReader.ReadAsync(candidate.Url, candidate.Excerpt, credential, token);
        }

        var access = state.ArticleAccess;
        bool HasArticleAccess(string? url) => access is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.GetLeftPart(UriPartial.Authority) == access.Origin;
        bool UsesPublisherExcerpt(string? url) => !HasArticleAccess(url) && supported?.FindForUrl(url) is not null;

        var candidates = await store.ReadCandidatesAsync(subscription, items, UsesPublisherExcerpt, ct);
        var articles = new ConcurrentDictionary<string, SourceArticle>();
        var credentialed = new List<NewsArticleCandidate>();
        var open = new List<NewsArticleCandidate>();
        foreach (var candidate in candidates)
        {
            if (HasArticleAccess(candidate.Url))
            {
                credentialed.Add(candidate);
            }
            else if (UsesPublisherExcerpt(candidate.Url))
            {
                // Taylor OS doesn't sign in to publishers, so the digest uses the feed excerpt for their articles.
                articles[candidate.Key] = Excerpt(candidate, NewsRefreshStore.PublisherExcerptReason);
            }
            else
            {
                open.Add(candidate);
            }
        }

        string? expired = null;
        if (access is not null)
        {
            var blocked = access.Status != NewsCredentialStatus.Connected;
            foreach (var candidate in credentialed)
            {
                NewsCredentialInput? input = null;
                if (!blocked)
                {
                    input = await credentials.ReadForFetchAsync(subscription, state.CredentialRevision,
                        NewsCredentialUse.Article, access.Origin, ct);
                }
                var article = input is null
                    ? Excerpt(candidate, access.Status == NewsCredentialStatus.Revoked
                        ? NewsCredentialStore.RevokedExcerptReason : NewsCredentialStore.ExpiredExcerptReason)
                    : await ReadArticleAsync(candidate,
                        RequestCredential(subscription, state.CredentialRevision, NewsCredentialUse.Article, access.Origin, input), ct);
                // An unreadable grant or a rejected credential expires the article access.
                if (!blocked && (input is null || article.AccessDenied))
                {
                    blocked = true;
                    expired = access.Origin;
                    article = Excerpt(candidate, NewsCredentialStore.ExpiredExcerptReason);
                }
                articles[candidate.Key] = article with { CredentialOrigin = access.Origin };
            }
        }

        await Parallel.ForEachAsync(open, new ParallelOptions
        {
            MaxDegreeOfParallelism = PublicHttpFetcher.MaxConcurrent,
            CancellationToken = ct
        }, async (candidate, token) =>
        {
            articles[candidate.Key] = await ReadArticleAsync(candidate, null, token);
        });
        return (articles, expired);
    }

    private static NewsRefreshFence Fence(JobContext context) =>
        new(context.Job.Lease.OwnerId, context.Job.Lease.JobId, context.Job.Lease.Token, context.Job.ExecutionId);

    private static SourceArticle Excerpt(NewsArticleCandidate candidate, string reason) => new(
        string.IsNullOrWhiteSpace(candidate.Excerpt) ? ArticleAvailability.Unavailable : ArticleAvailability.FeedExcerptOnly,
        reason, null);

    private NewsRequestCredential RequestCredential(Guid subscription, Guid revision, NewsCredentialUse use,
        string origin, NewsCredentialInput input) => new(origin, input,
        ct => credentials.IsCurrentAsync(subscription, revision, use, origin, ct));
}
