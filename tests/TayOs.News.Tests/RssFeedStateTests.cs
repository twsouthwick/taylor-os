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
    [PostgresFact]
    public async Task ProviderStateCommitsOnlyWithTheEntriesAndIsOwnedByTheSource()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        var id = await SeedAsync(factory, owner, "reader");
        var contexts = new OwnerContexts(factory);
        using var fetcher = NewsFeedTests.FakeFetcher(_ => RssResponse("Headline", "Excerpt"));
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var user = await services.GetRequiredService<IServiceScopeFactory>().CreateUserScopeAsync(TestUsers.User(owner).User);
        var owned = user.ServiceProvider.GetRequiredService<ITayOsUser>();
        var source = Assert.IsAssignableFrom<IFeedSource>(owned.Feed(id));
        Assert.Same(source, Assert.Single(owned.Feeds));
        Assert.Equal((id, FeedSourceKind.Feed, "reader"), (source.Id, source.Kind, source.Title));
        var read = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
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
        Assert.Null(otherScope.ServiceProvider.GetRequiredService<ITayOsUser>().Feed(id));
        var otherFeatures = new FeatureCollection();
        await otherScope.ServiceProvider.GetRequiredService<IFeatureChain<IFeedFeatureContext>>().AddFeaturesAsync(
            new OtherOwnerContext(new OtherOwnerSource(id, source.Kind, source.Url, otherFeatures), otherScope.ServiceProvider,
                other, async (validators, ct) =>
                {
                    Assert.Null(validators);
                    using var response = RssResponse("Headline", "Excerpt");
                    return new(source.Url, source.Url, await response.Content.ReadAsByteArrayAsync(ct), null,
                        new(source.Url.AbsoluteUri, response.Headers.ETag?.Tag, response.Content.Headers.LastModified));
                }), default);
        Assert.False((await otherFeatures.Get<IFeedEntriesFeature>()!.ReadAsync(default)).NotModified);
        var subscriptions = new NewsSubscriptionStore(contexts.For(owner),
            services.GetRequiredService<IOwnerChangePublisher>(), services.GetServices<IDbFeedStateCleanup>());
        Assert.True(await subscriptions.RemoveAsync(id));
        Assert.Empty(await ReadRssStatesAsync(db));
        Assert.Single(await db.NewsEntries.ToListAsync());
        Assert.True(source.ChangeToken.HasChanged);
        // Until it's read again the entry stays; the read rebinds only feed entries and leaves the user's other features.
        Assert.Same(source, owned.Feed(id));
        var unrelated = new object();
        owned.Features.Set(unrelated);
        Assert.Empty(await owned.ReadFeedsAsync(default));
        Assert.Null(await owned.ReadFeedAsync(id, default));
        Assert.Same(unrelated, owned.Features.Get<object>());

        Task<NewsRefreshOutcome?> SaveAsync(FeedItem item) => store.SaveAsync(new(owner, job.Id, job.LeaseToken),
            job.ExecutionId, id, read.StateUpdate, [item], new Dictionary<string, SourceArticle>(), null, false, default);
    }

    [PostgresFact]
    public async Task CredentialRevisionInvalidatesTheCacheAndSignInControlsFeatureBinding()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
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
        var source = await ResolveAsync();
        var initial = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
        Assert.False(initial.NotModified);
        await using var db = contexts.CreateDbContext(owner);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.ApplyFeedStateAsync(initial.StateUpdate, complete: true, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        var unchanged = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
        Assert.True(unchanged.NotModified);
        Assert.Equal(initial.CanonicalUrl, unchanged.CanonicalUrl);
        Assert.NotNull(unchanged.StateUpdate);

        var subscriptions = new NewsSubscriptionStore(contexts.For(owner), services.GetRequiredService<IOwnerChangePublisher>());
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
        var full = await (await ResolveAsync()).Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
        Assert.Equal(initial.Entries, full.Entries);
        Assert.False(full.NotModified);

        Assert.True(await credentials.SaveAsync(id, null, NewsCredentialUse.Feed, origin,
            new(NewsCredentialScheme.Bearer, null, "test-feed-token"), default));
        var connected = await ResolveAsync();
        Assert.Single((await connected.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default)).Entries!);
        Assert.True(await credentials.RevokeAsync(id, NewsCredentialUse.Feed, default));
        Assert.True(connected.ChangeToken.HasChanged);
        var blocked = await ResolveAsync();
        Assert.Null(blocked.Features.Get<IFeedEntriesFeature>());
        Assert.Equal(4, calls);

        async Task<IFeedSource> ResolveAsync()
        {
            return Assert.IsAssignableFrom<IFeedSource>(
                await user.ServiceProvider.GetRequiredService<ITayOsUser>().ReadFeedAsync(id, default));
        }
    }

    private sealed record OtherOwnerSource(Guid Id, FeedSourceKind Kind, Uri Url, IFeatureCollection Features) : IFeedSource
    {
        public string Title => Url.Host;
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => Microsoft.Extensions.FileProviders.NullChangeToken.Singleton;
    }

    private sealed record OtherOwnerContext(IFeedSource Host, IServiceProvider Services, Guid OwnerId,
        Func<FeedValidators?, CancellationToken, Task<FeedResponse>> Fetch) : IFeedFeatureContext
    {
        public Guid CredentialRevision => Guid.Empty;
        public bool CredentialRequired => false;
        public IFeedCredential? Credential => null;
        public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) => Fetch(validators, ct);
    }
}
