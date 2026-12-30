using Microsoft.AspNetCore.Http.Features;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AReplayedRefreshAndLaterConditionalRefreshesKeepOneStableEntryPerFeed()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var user = await host.OpenAsync("reader");
        var alpha = await host.FollowAsync(user, "https://alpha.example/feed?synthetic=only", "alpha");
        await host.FollowAsync(user, "https://beta.example/feed?synthetic=only", "beta");
        var calls = 0;
        host.Respond = request =>
        {
            calls++;
            var response = RssResponse("Original", "Excerpt");
            if (calls > 2)
            {
                Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                Assert.Equal(Modified, request.Headers.IfModifiedSince);
                if (request.RequestUri!.Host == "alpha.example")
                {
                    response.Dispose();
                    response = calls <= 4 ? new HttpResponseMessage(HttpStatusCode.NotModified) : RssResponse("Revised", "Changed");
                }
            }
            return response;
        };
        var orchestrator = user.Jobs;
        var work = await orchestrator.QueueAsync(Request("initial"));
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(Request("initial"))).Id);

        await using var claimScope = await host.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var firstAttempt = Assert.IsType<JobSnapshot>(await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        var workerUser = await host.OpenAsync(firstAttempt.OwnerId);
        var handler = claimScope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();
        await handler.RunAsync(JsonSerializer.Deserialize<NewsRefreshPayload>(firstAttempt.Payload)!,
            TestUsers.Execution(firstAttempt, claimScope.ServiceProvider.GetRequiredService<IJobLeaseStore>(), user: workerUser),
            default);

        var original = await host.ReadEntriesAsync(user);
        Assert.Equal(2, original.Count);
        Assert.Single(original.Select(entry => entry.Key).Distinct());
        var originalAlpha = Assert.Single(original, entry => entry.SubscriptionId == alpha);
        Assert.Equal("F98C3F19CCE6EB42DB8EF610F81DCD568E9FA1D5A783477ABEDBAE94CFD6CDBB", originalAlpha.ContentHash);

        // Simulate process loss after saving both feeds but before finalizing the job.
        await using var db = new OwnerContexts(host.Factory).CreateDbContext(user.Id);
        await db.Jobs.Where(job => job.Id == firstAttempt.Id).ExecuteUpdateAsync(setters =>
            setters.SetProperty(job => job.LeaseUntil, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));
        await host.StartWorkerAsync();
        var replayed = await WaitAsync(user, work.Id, item => item.IsTerminal);
        Assert.Equal(WorkItemStatus.Completed, replayed.Status);
        Assert.Equal(2, replayed.SuccessfulSteps);
        Assert.Equal(2, calls);
        Assert.Equal(2, await db.Jobs.Where(job => job.Id == firstAttempt.Id).Select(job => job.Attempts).SingleAsync());

        var unchanged = await host.RefreshAsync(user, "unchanged");
        Assert.Equal("No new or updated news.", unchanged.Message);
        Assert.Equal(4, calls); // Alpha returned 304; Beta sent the same bytes again.
        Assert.Equal(originalAlpha.ContentHash,
            Assert.Single(await host.ReadEntriesAsync(user), entry => entry.SubscriptionId == alpha).ContentHash);

        // Act
        var changed = await host.RefreshAsync(user, "changed");

        // Assert
        Assert.Equal("1 new or updated news entry.", changed.Message);
        var entries = await host.ReadEntriesAsync(user);
        Assert.Equal(2, entries.Count);
        var updated = Assert.Single(entries, entry => entry.SubscriptionId == alpha);
        Assert.Equal((originalAlpha.Key, originalAlpha.FirstSeenAtUtc, "Revised", "Changed"),
            (updated.Key, updated.FirstSeenAtUtc, updated.Title, updated.Excerpt));
        Assert.NotEqual(originalAlpha.ContentHash, updated.ContentHash);
    }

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
