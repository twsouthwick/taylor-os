using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class RssFeedStateTests(PostgresFixture postgres)
{
    [Fact]
    [Trait("Category", "Unit")]
    public void PlatformAndRssMigrationsAgreeWithTheirOwnModels()
    {
        using var services = TestFeedSources.Services();
        var model = Assert.Single(services.GetServices<IDbModelBuilderPlugin>());
        var options = new DbContextOptionsBuilder<TayOsDbContext>(TayOsDbContextDesignFactory.CreateOptions())
            .UseModelPlugins([model]).Options;
        using var platform = new TayOsDbContext(options);
        var contextType = typeof(PluginMigrationsDbContext<>).MakeGenericType(model.GetType());
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var rssOptions = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        rssOptions.UseNpgsql("Host=127.0.0.1;Database=taylordb");
        using var rss = (DbContext)Activator.CreateInstance(contextType, rssOptions.Options)!;
        Assert.False(platform.Database.HasPendingModelChanges());
        Assert.False(rss.Database.HasPendingModelChanges());
        Assert.EndsWith("_InitialCreate", Assert.Single(rss.Database.GetMigrations()), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task ProviderStateCommitsOnlyWithTheEntriesAndIsOwnedByTheSource()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateRssContextFactoryAsync(database);
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        var id = await SeedAsync(factory, owner, "reader");
        var contexts = new OwnerContexts(factory);
        using var fetcher = NewsFeedTests.FakeFetcher(_ => RssResponse("Headline", "Excerpt"));
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var user = await services.GetRequiredService<IServiceScopeFactory>().CreateUserScopeAsync(TestUsers.User(owner).User);
        var resolver = user.ServiceProvider.GetRequiredService<IFeedSourceResolver>();
        var source = Assert.IsAssignableFrom<IFeedSource>(await resolver.GetAsync(id, default));
        Assert.Equal((id, FeedSourceKind.Feed, "reader"), (source.Id, source.Kind, source.Title));
        var read = await source.Require<IFeedEntriesFeature>().ReadAsync(default);
        var entry = Assert.Single(read.Entries!);
        Assert.NotNull(read.StateUpdate);
        await using var db = contexts.CreateDbContext(owner);
        Assert.Empty(await ReadRssStatesAsync(db));

        await user.ServiceProvider.GetRequiredService<IAgentOrchestratorService>().QueueAsync(Request("transaction"));
        await using var system = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var job = Assert.IsType<JobSnapshot>(await system.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        var store = user.ServiceProvider.GetRequiredService<INewsRefreshStore>();
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(entry with { Title = new string('x', 257) }));
        Assert.Empty(await db.NewsEntries.ToListAsync());
        Assert.Empty(await ReadRssStatesAsync(db));
        Assert.NotNull(await SaveAsync(entry));
        Assert.Equal(entry.Key, Assert.Single(await db.NewsEntries.ToListAsync()).Key);
        var state = Assert.Single(await ReadRssStatesAsync(db));
        Assert.Equal((owner, id, "\"v1\""), (state.OwnerId, state.SubscriptionId, state.ETag));
        Assert.Equal(read.CanonicalUrl.AbsoluteUri, state.ValidatorUrl);

        await using var otherDb = contexts.CreateDbContext(other);
        Assert.Empty(await ReadRssStatesAsync(otherDb));
        await using var otherScope = await services.GetRequiredService<IServiceScopeFactory>().CreateUserScopeAsync(TestUsers.User(other).User);
        var otherResolver = otherScope.ServiceProvider.GetRequiredService<IFeedSourceResolver>();
        Assert.Null(await otherResolver.GetAsync(id, default));
        var otherProvider = otherScope.ServiceProvider.GetRequiredKeyedService<IFeedProvider>(FeedSourceKind.Feed.Id);
        var otherFeatures = new FeatureCollection();
        otherProvider.BindFeatures(new(other, id, source.Kind, source.Url, Guid.Empty, false, null, async (validators, ct) =>
        {
            Assert.Null(validators);
            using var response = RssResponse("Headline", "Excerpt");
            return new(source.Url, source.Url, await response.Content.ReadAsByteArrayAsync(ct), null,
                new(source.Url.AbsoluteUri, response.Headers.ETag?.Tag, response.Content.Headers.LastModified));
        }), otherFeatures);
        Assert.False((await otherFeatures.Get<IFeedEntriesFeature>()!.ReadAsync(default)).NotModified);
        var subscriptions = new NewsSubscriptionStore(contexts.For(owner), TimeProvider.System,
            services.GetRequiredService<IOwnerChangePublisher>());
        Assert.True(await subscriptions.RemoveAsync(id));
        Assert.Empty(await ReadRssStatesAsync(db));
        Assert.Single(await db.NewsEntries.ToListAsync());
        Assert.Null(await resolver.GetAsync(id, default));

        Task<NewsRefreshOutcome?> SaveAsync(FeedItem item) => store.SaveAsync(new(owner, job.Id, job.LeaseToken),
            job.ExecutionId, id, read.StateUpdate, [item], new Dictionary<string, SourceArticle>(), null, false, default);
    }

    [PostgresFact]
    public async Task CredentialRevisionInvalidatesTheCacheAndSignInControlsFeatureBinding()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateRssContextFactoryAsync(database);
        var owner = await CreateOwnerAsync(factory, "reader");
        var id = await SeedAsync(factory, owner, "reader");
        var contexts = new OwnerContexts(factory);
        var clock = new FakeTimeProvider();
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            switch (++calls)
            {
                case 1 or 3:
                    Assert.Empty(request.Headers.IfNoneMatch);
                    return Task.FromResult(RssResponse("Headline", "Excerpt"));
                case 2:
                    Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                default:
                    Assert.Equal("test-feed-token", request.Headers.Authorization?.Parameter);
                    return Task.FromResult(RssResponse("Headline", "Excerpt"));
            }
        });
        await using var services = JobServices(factory, fetcher).AddSingleton<TimeProvider>(clock).BuildServiceProvider();
        await using var user = await services.GetRequiredService<IServiceScopeFactory>().CreateUserScopeAsync(TestUsers.User(owner).User);
        var resolver = user.ServiceProvider.GetRequiredService<IFeedSourceResolver>();
        var source = await ResolveAsync();
        var initial = await source.Require<IFeedEntriesFeature>().ReadAsync(default);
        Assert.False(initial.NotModified);
        await using var db = contexts.CreateDbContext(owner);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.ApplyFeedStateAsync(initial.StateUpdate, complete: true, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        var unchanged = await source.Require<IFeedEntriesFeature>().ReadAsync(default);
        Assert.True(unchanged.NotModified);
        Assert.Equal(initial.CanonicalUrl, unchanged.CanonicalUrl);
        Assert.NotNull(unchanged.StateUpdate);

        var subscriptions = new NewsSubscriptionStore(contexts.For(owner), clock, services.GetRequiredService<IOwnerChangePublisher>());
        var feed = Assert.Single(await subscriptions.ListAsync());
        Assert.Equal(NewsEditResult.Updated, await subscriptions.EditAsync(id, feed.Version, "Renamed", null, false));
        Assert.True(source.ChangeToken.HasChanged);
        source = await ResolveAsync();
        Assert.Equal("Renamed", source.Title);

        var credentials = user.ServiceProvider.GetRequiredService<NewsCredentialStore>();
        const string origin = "https://reader.example";
        Assert.True(await credentials.SaveAsync(id, null, NewsCredentialUse.Article, origin,
            new(NewsCredentialScheme.Bearer, null, "test-article-token"), default));
        Assert.True(source.ChangeToken.HasChanged);
        Assert.Equal(Guid.Empty, Assert.Single(await ReadRssStatesAsync(db)).CredentialRevision);
        var full = await (await ResolveAsync()).Require<IFeedEntriesFeature>().ReadAsync(default);
        Assert.Equal(initial.Entries, full.Entries);
        Assert.False(full.NotModified);

        Assert.True(await credentials.SaveAsync(id, null, NewsCredentialUse.Feed, origin,
            new(NewsCredentialScheme.Bearer, null, "test-feed-token"), default));
        var connected = await ResolveAsync();
        Assert.Single((await connected.Require<IFeedEntriesFeature>().ReadAsync(default)).Entries!);
        Assert.True(await credentials.RevokeAsync(id, NewsCredentialUse.Feed, default));
        Assert.True(connected.ChangeToken.HasChanged);
        var blocked = await ResolveAsync();
        Assert.False(blocked.Has<IFeedEntriesFeature>());
        Assert.Equal(FeatureUnavailableReason.NotAllowed,
            Assert.Throws<FeatureUnavailableException>(() => blocked.Require<IFeedEntriesFeature>()).Reason);
        Assert.Equal(4, calls);

        async Task<IFeedSource> ResolveAsync() => Assert.IsAssignableFrom<IFeedSource>(await resolver.GetAsync(id, default));
    }
}
