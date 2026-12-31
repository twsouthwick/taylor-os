using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshTests(PostgresFixture postgres)
{
    private const string AlphaUrl = "https://alpha.example/feed?synthetic=only";
    private const string BetaUrl = "https://beta.example/feed?synthetic=only";

    [PostgresFact]
    public async Task AReclaimedRefreshKeepsOneStableEntryPerFeedWithoutRefetching()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var user = await host.OpenAsync("reader");
        var alpha = await host.FollowAsync(user, AlphaUrl, "alpha");
        var beta = await host.FollowAsync(user, BetaUrl, "beta");
        host.Respond = _ => RssResponse("Original", "Excerpt");
        var work = await user.Jobs.QueueAsync(Request("initial"));

        await using var claimScope = await host.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var firstAttempt = Assert.IsType<JobSnapshot>(await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        var workerUser = await host.OpenAsync(firstAttempt.OwnerId);
        var handler = claimScope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();
        await handler.RunAsync(JsonSerializer.Deserialize<NewsRefreshPayload>(firstAttempt.Payload)!,
            TestUsers.Execution(firstAttempt, claimScope.ServiceProvider.GetRequiredService<IJobLeaseStore>(), user: workerUser),
            default);

        var original = await host.ReadEntriesAsync(user);
        // Simulate process loss after saving both feeds but before finalizing the job.
        await using var db = new OwnerContexts(host.Factory).CreateDbContext(user.Id);
        await db.Jobs.Where(job => job.Id == firstAttempt.Id).ExecuteUpdateAsync(setters =>
            setters.SetProperty(job => job.LeaseUntil, host.Time.GetUtcNow() - TimeSpan.FromMinutes(1)));

        // Act
        await host.StartWorkerAsync();
        var replayed = await WaitAsync(user, work.Id, item => item.IsTerminal);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, replayed.Status);
        Assert.Equal(2, replayed.SuccessfulSteps);
        Assert.Equal(new[] { AlphaUrl, BetaUrl }, FeedRequests(host).Select(request => request.RequestUri!.AbsoluteUri).Order());
        Assert.Equal(2, await db.Jobs.Where(job => job.Id == firstAttempt.Id).Select(job => job.Attempts).SingleAsync());
        Assert.Single(original, entry => entry.SubscriptionId == alpha);
        Assert.Single(original, entry => entry.SubscriptionId == beta);
        Assert.Single(original.Select(entry => entry.Key).Distinct());
        Assert.Equal(original.OrderBy(entry => entry.SubscriptionId),
            (await host.ReadEntriesAsync(user)).OrderBy(entry => entry.SubscriptionId));
    }

    [PostgresFact]
    public async Task AConditionalRefreshKeepsSavedEntriesWhenFeedsReturnNotModifiedOrTheSameContent()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var user = await host.OpenAsync("reader");
        await host.FollowAsync(user, AlphaUrl);
        await host.FollowAsync(user, BetaUrl);
        host.Respond = _ => RssResponse("Original", "Excerpt");
        await host.StartWorkerAsync();
        await host.RefreshAsync(user, "initial");
        var original = await host.ReadEntriesAsync(user);
        var requestCount = FeedRequests(host).Count();
        host.Respond = request => request.RequestUri!.AbsoluteUri == AlphaUrl
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : RssResponse("Original", "Excerpt");

        // Act
        var unchanged = await host.RefreshAsync(user, "unchanged");

        // Assert
        Assert.Equal(WorkItemStatus.Completed, unchanged.Status);
        Assert.Equal("No new or updated news.", unchanged.Message);
        var requests = FeedRequests(host).Skip(requestCount).OrderBy(request => request.RequestUri!.AbsoluteUri).ToArray();
        Assert.Equal(new[] { AlphaUrl, BetaUrl }, requests.Select(request => request.RequestUri!.AbsoluteUri));
        Assert.All(requests, request =>
        {
            Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Assert.Equal(Modified, request.Headers.IfModifiedSince);
        });
        Assert.Equal(2, original.Count);
        Assert.Equal(original.OrderBy(entry => entry.SubscriptionId),
            (await host.ReadEntriesAsync(user)).OrderBy(entry => entry.SubscriptionId));
    }

    [PostgresFact]
    public async Task AChangedFeedUpdatesItsEntryWithoutChangingItsKeyOrFirstSeenTime()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var user = await host.OpenAsync("reader");
        await host.FollowAsync(user, AlphaUrl);
        host.Respond = _ => RssResponse("Original", "Excerpt");
        await host.StartWorkerAsync();
        await host.RefreshAsync(user, "initial");
        var original = Assert.Single(await host.ReadEntriesAsync(user));
        host.Respond = _ => RssResponse("Revised", "Changed");

        // Act
        var changed = await host.RefreshAsync(user, "changed");

        // Assert
        Assert.Equal(WorkItemStatus.Completed, changed.Status);
        Assert.Equal("1 new or updated news entry.", changed.Message);
        var updated = Assert.Single(await host.ReadEntriesAsync(user));
        Assert.Equal((original.Key, original.FirstSeenAtUtc, "Revised", "Changed"),
            (updated.Key, updated.FirstSeenAtUtc, updated.Title, updated.Excerpt));
        Assert.NotEqual(original.ContentHash, updated.ContentHash);
    }

    private static IEnumerable<ScriptedHttpHandler.CapturedRequest> FeedRequests(NewsPostgresHost host) =>
        host.Http.Requests.Where(request => request.RequestUri!.AbsolutePath == "/feed");

    internal static TabWorkRequest Request(string id) =>
        new(id, "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews);

    /// <summary>Waits for a job state, rereading it each time the owner's jobs change rather than polling.</summary>
    internal static async Task<WorkItemProgress> WaitAsync(ITayOsUser user, string id, Func<WorkItemProgress, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        WorkItemProgress? latest = null;
        try
        {
            while (true)
            {
                // Watch before reading, so a change that commits during the read still wakes the wait.
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = user.Changes.Watch(ChangeTopic.Jobs)
                    .RegisterChangeCallback(state => ((TaskCompletionSource)state!).TrySetResult(), changed);
                latest = await user.Jobs.GetByIdAsync(id, timeout.Token);
                if (latest is not null && predicate(latest))
                {
                    return latest;
                }
                await changed.Task.WaitAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"News job did not reach the expected state: {latest?.Status}: {latest?.Message}");
        }
    }

    private static readonly DateTimeOffset Modified = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    internal static HttpResponseMessage RssResponse(string title, string excerpt) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"""
            <rss version="2.0"><channel><title>Synthetic</title><link>https://publisher.example/</link><description>Fixture</description>
              <item><guid>same-id</guid><title>{title}</title><description>{excerpt}</description></item>
            </channel></rss>
            """) { Headers = { LastModified = Modified } },
        Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"") }
    };
}
