using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshSchedulingTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ConcurrentTicksQueueOneRefreshForAnOwnerWithActiveFeedsAndItCarriesOnlyThoseFeeds()
    {
        // Arrange
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        var alpha = await SeedAsync(factory, owner, "alpha");
        var beta = await SeedAsync(factory, owner, "beta");
        await SeedAsync(factory, owner, "paused", paused: true);
        await SeedAsync(factory, other, "other", paused: true);
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("No fetches in this test."));
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var scopes = services.GetRequiredService<IOwnerScopeFactory>();
        using var scheduler = new NewsRefreshScheduler(scopes, new NewsRefreshDueOwners(scopes),
            Options.Create(new NewsRefreshOptions()), new FakeTimeProvider(DateTimeOffset.UtcNow),
            services.GetRequiredService<ITransientFailureDetector>(), NullLogger<NewsRefreshScheduler>.Instance);

        // Act
        await Task.WhenAll(scheduler.RunOnceAsync(default), scheduler.RunOnceAsync(default));

        // Assert
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.True(job.ReplaySafe);
        using var payload = JsonDocument.Parse(job.Payload);
        Assert.Empty(payload.RootElement.GetProperty("OpmlListIds").EnumerateArray());
        Assert.Equal(new[] { alpha, beta }.Order(), payload.RootElement.GetProperty("SubscriptionIds")
            .EnumerateArray().Select(id => id.GetGuid()).Order());
        await using var otherDb = new OwnerContexts(factory).CreateDbContext(other);
        Assert.Empty(await otherDb.Jobs.ToListAsync());
    }
}
