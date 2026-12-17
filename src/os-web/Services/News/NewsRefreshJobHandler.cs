using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed record NewsRefreshPayload(Guid[] SubscriptionIds);

internal sealed class NewsRefreshJobHandler(
    OwnerScopedDbContextFactory contexts,
    PublicHttpFetcher fetcher,
    TimeProvider time,
    ILogger<NewsRefreshJobHandler> logger) : IJobHandler<NewsRefreshPayload>
{
    internal const string Source = "news";
    internal const string Title = "Refresh news feeds";
    internal const int RetainedArticlesPerOwner = 100;
    private const int ArticlesPerFeedRefresh = 12;

    public async Task<JobOutcome> RunAsync(NewsRefreshPayload payload, JobExecution execution, CancellationToken ct)
    {
        var result = new JobResult([], [], 0, 0);
        var changed = 0;
        var retry = false;
        try
        {
            for (var index = 0; index < payload.SubscriptionIds.Length; index++)
            {
                var outcome = await RefreshAsync(payload.SubscriptionIds[index], execution, ct);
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
                    Math.Max(execution.Progress, (int)((index + 1L) * 90 / payload.SubscriptionIds.Length)),
                    $"Checked {index + 1} of {payload.SubscriptionIds.Length} feeds; {result.FailedSteps} failed.", result, ct);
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

    private async Task<FeedOutcome?> RefreshAsync(Guid id, JobExecution execution, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(execution.OwnerId, ct);
        var previous = await db.NewsSubscriptions.AsNoTracking().SingleOrDefaultAsync(feed => feed.Id == id && !feed.IsPaused, ct);
        if (previous is null)
        {
            return null;
        }

        // A crash between saving the feed and reporting progress must not repeat a committed success.
        if (previous.LastRefreshExecutionId == execution.ExecutionId
            && (previous.RefreshError is null || (!previous.RefreshErrorIsTransient && previous.LastRefreshJobId == execution.Id)))
        {
            return new FeedOutcome(previous.LastRefreshChangedEntries, previous.RefreshError, previous.RefreshErrorIsTransient);
        }

        FeedResponse? response = null;
        string? documentHash = null;
        IReadOnlyCollection<FeedItem>? items = null;
        FeedInputException? error = null;
        try
        {
            var validators = previous.ValidatorUrl is { } url && previous.DocumentHash is not null
                ? new FeedValidators(url, previous.ETag, previous.LastModified) : null;
            response = await fetcher.FetchAsync(PublicHttpFetcher.ParseUrl(previous.FeedUrl), ct, validators);
            if (!response.NotModified)
            {
                if (response.Partial)
                {
                    throw new FeedInputException("The feed response was incomplete.");
                }
                documentHash = HashDocument(response);
                if (documentHash != previous.DocumentHash)
                {
                    items = FeedXml.ReadItems(response.Body, response.FinalUrl, response.Charset);
                }
            }
        }
        catch (FeedInputException ex)
        {
            error = ex;
        }

        var articles = error is null ? await ReadArticlesAsync(db, id, items, ct) : null;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, execution.OwnerId, ct);
        // Lock the feed before the job lease so a subscription edit cannot race the paused check.
        var rows = await db.NewsSubscriptions.FromSql($"""
            SELECT *, xmin FROM news_subscriptions WHERE "OwnerId" = {execution.OwnerId} AND "Id" = {id} FOR UPDATE
            """).ToListAsync(ct);
        if (rows.SingleOrDefault() is not { IsPaused: false } feed)
        {
            return null;
        }

        if (await execution.LockLeaseAsync(db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);
        }

        var changed = 0;
        if (error is null)
        {
            var now = time.GetUtcNow();
            changed = await SaveEntriesAsync(db, feed, items ?? [], articles!, now, ct);
            feed.ValidatorUrl = response!.Validators.Url;
            feed.ETag = response.Validators.ETag;
            feed.LastModified = response.Validators.LastModified;
            feed.DocumentHash = documentHash ?? feed.DocumentHash;
            feed.LastSuccessfulRefreshAtUtc = now;
        }

        feed.RefreshError = error?.Message;
        feed.RefreshErrorIsTransient = error?.IsTransient ?? false;
        feed.LastRefreshExecutionId = execution.ExecutionId;
        feed.LastRefreshJobId = execution.Id;
        feed.LastRefreshChangedEntries = changed;
        await db.SaveChangesAsync(ct);
        if (articles?.Values.Any(result => result.Article is not null) == true)
        {
            await TrimArticlesAsync(db, ct);
        }
        await tx.CommitAsync(ct);
        return new FeedOutcome(changed, feed.RefreshError, feed.RefreshErrorIsTransient);
    }

    private async Task<ConcurrentDictionary<string, SourceArticle>> ReadArticlesAsync(TayOsDbContext db,
        Guid subscription, IReadOnlyCollection<FeedItem>? items, CancellationToken ct)
    {
        var entries = db.NewsEntries.Where(entry => entry.SubscriptionId == subscription);
        var now = time.GetUtcNow();
        var pending = await entries.Where(entry => entry.ArticleStatus == null || entry.ArticleRetryAtUtc <= now)
            .OrderBy(entry => entry.ArticleStatus != null).ThenBy(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.Key)
            .Select(entry => new ArticleCandidate(entry.Key, entry.Url, entry.Excerpt))
            .Take(ArticlesPerFeedRefresh).ToListAsync(ct);
        var candidates = pending.ToDictionary(entry => entry.Key);
        if (items is { Count: > 0 })
        {
            var keys = items.Select(item => item.Key).ToArray();
            var urls = await entries.Where(entry => keys.Contains(entry.Key))
                .Select(entry => new { entry.Key, entry.Url, entry.ArticleStatus }).ToDictionaryAsync(entry => entry.Key, ct);
            foreach (var item in items)
            {
                if (candidates.ContainsKey(item.Key)
                    || (candidates.Count < ArticlesPerFeedRefresh
                        && (!urls.TryGetValue(item.Key, out var stored) || stored.Url != item.Url || stored.ArticleStatus is null)))
                {
                    candidates[item.Key] = new(item.Key, item.Url, item.Excerpt);
                }
            }
        }

        var articles = new ConcurrentDictionary<string, SourceArticle>();
        await Parallel.ForEachAsync(candidates.Values, new ParallelOptions
        {
            MaxDegreeOfParallelism = PublicHttpFetcher.MaxConcurrent,
            CancellationToken = ct
        }, async (candidate, token) =>
        {
            articles[candidate.Key] = await ArticleReader.ReadAsync(fetcher, candidate.Url, candidate.Excerpt, token);
        });
        return articles;
    }

    private static Task<int> TrimArticlesAsync(TayOsDbContext db, CancellationToken ct) =>
        db.NewsEntries.Where(entry => entry.ArticleText != null)
            .OrderByDescending(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key)
            .Skip(RetainedArticlesPerOwner)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.ArticleText, (string?)null)
                .SetProperty(entry => entry.ArticleTitle, (string?)null)
                .SetProperty(entry => entry.ArticleAuthor, (string?)null)
                .SetProperty(entry => entry.ArticlePublishedAtUtc, (DateTimeOffset?)null)
                .SetProperty(entry => entry.ArticleReason, "The full article was retrieved, but its text was removed by the retention limit."), ct);

    private static async Task<int> SaveEntriesAsync(TayOsDbContext db, NewsSubscription feed,
        IReadOnlyCollection<FeedItem> items, IReadOnlyDictionary<string, SourceArticle> articles,
        DateTimeOffset now, CancellationToken ct)
    {
        var keys = items.Select(item => item.Key).Union(articles.Keys).ToArray();
        var stored = await db.NewsEntries.Where(entry => entry.SubscriptionId == feed.Id && keys.Contains(entry.Key))
            .ToDictionaryAsync(entry => entry.Key, ct);
        var changed = new HashSet<string>();
        foreach (var item in items)
        {
            var hash = item.ContentHash();
            if (!stored.TryGetValue(item.Key, out var entry))
            {
                entry = new NewsEntry
                {
                    OwnerId = feed.OwnerId, SubscriptionId = feed.Id, Key = item.Key, ContentHash = hash,
                    Title = item.Title, FeedTitle = feed.Title, FirstSeenAtUtc = now
                };
                db.NewsEntries.Add(entry);
                stored.Add(item.Key, entry);
            }
            else if (entry.ContentHash == hash)
            {
                continue;
            }

            if (entry.Url != item.Url || (entry.ArticleStatus is ArticleAvailability.FeedExcerptOnly or ArticleAvailability.Unavailable
                && (entry.Excerpt is null) != (item.Excerpt is null)))
            {
                SetArticle(entry, null);
            }
            entry.ContentHash = hash;
            entry.Title = item.Title;
            entry.Url = item.Url;
            entry.Excerpt = item.Excerpt;
            entry.PublishedAtUtc = item.PublishedAtUtc;
            changed.Add(item.Key);
        }
        foreach (var (key, article) in articles)
        {
            if (stored.TryGetValue(key, out var entry))
            {
                var statusChanged = entry.ArticleStatus != article.Availability || entry.ArticleReason != article.Reason;
                SetArticle(entry, article);
                entry.ArticleRetryAtUtc = article.Retryable ? now.AddHours(1) : null;
                if (statusChanged)
                {
                    changed.Add(key);
                }
            }
        }
        return changed.Count;
    }

    private static void SetArticle(NewsEntry entry, SourceArticle? result)
    {
        entry.ArticleStatus = result?.Availability;
        entry.ArticleReason = result?.Reason;
        entry.ArticleText = result?.Article?.Text;
        entry.ArticleTitle = result?.Article?.Title;
        entry.ArticleAuthor = result?.Article?.Author;
        entry.ArticlePublishedAtUtc = result?.Article?.PublishedAtUtc;
        entry.ArticleRetryAtUtc = null;
    }

    private sealed record ArticleCandidate(string Key, string? Url, string? Excerpt);

    private static string HashDocument(FeedResponse response)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { response.FinalUrl, response.Charset }));
        hash.AppendData(response.Body);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed record FeedOutcome(int Changed, string? Error, bool ErrorIsTransient);
}
