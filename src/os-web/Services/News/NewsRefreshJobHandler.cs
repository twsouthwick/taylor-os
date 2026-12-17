using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed class NewsRefreshJobHandler(
    NewsRefreshStore store,
    PublicHttpFetcher fetcher,
    ILogger<NewsRefreshJobHandler> logger) : IJobHandler<NewsRefreshPayload>
{
    internal const string Source = "news";
    internal const string Title = "Refresh news feeds";
    internal const int RetainedArticlesPerOwner = NewsRefreshStore.RetainedArticlesPerOwner;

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

    private async Task<NewsRefreshOutcome?> RefreshAsync(Guid id, JobExecution execution, CancellationToken ct)
    {
        var previous = await store.ReadAsync(execution.OwnerId, id, ct);
        if (previous is null)
        {
            return null;
        }

        // A crash between saving the feed and reporting progress must not repeat a committed success.
        if (previous.LastRefreshExecutionId == execution.ExecutionId
            && (previous.RefreshError is null || (!previous.RefreshErrorIsTransient && previous.LastRefreshJobId == execution.Id)))
        {
            return new NewsRefreshOutcome(previous.LastRefreshChangedEntries, previous.RefreshError, previous.RefreshErrorIsTransient);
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

        var articles = error is null ? await ReadArticlesAsync(execution.OwnerId, id, items, ct) : null;
        return await store.SaveAsync(execution.Lease, execution.ExecutionId, id, response?.Validators,
            documentHash, items, articles, error?.Message, error?.IsTransient ?? false, ct);
    }

    private async Task<ConcurrentDictionary<string, SourceArticle>> ReadArticlesAsync(Guid owner,
        Guid subscription, IReadOnlyCollection<FeedItem>? items, CancellationToken ct)
    {
        var candidates = await store.ReadCandidatesAsync(owner, subscription, items, ct);
        var articles = new ConcurrentDictionary<string, SourceArticle>();
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = PublicHttpFetcher.MaxConcurrent,
            CancellationToken = ct
        }, async (candidate, token) =>
        {
            articles[candidate.Key] = await ArticleReader.ReadAsync(fetcher, candidate.Url, candidate.Excerpt, token);
        });
        return articles;
    }

    private static string HashDocument(FeedResponse response)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { response.FinalUrl, response.Charset }));
        hash.AppendData(response.Body);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
