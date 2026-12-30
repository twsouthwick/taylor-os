using System.Net;
using Microsoft.AspNetCore.Http.Features;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class RssFeedStateTests(PostgresFixture postgres)
{
    private const string FeedUrl = "https://reader.example/feed?synthetic=only";
    private const string Origin = "https://reader.example";

    [PostgresFact]
    public async Task AFeedsProviderStateIsSavedOnlyWithItsEntriesForItsOwnerAndDroppedWhenItIsRemoved()
    {
        // Arrange
        await using var test = await SavedFeed.CreateAsync(postgres);
        var other = await test.Host.OpenAsync("other");
        FeedValidators? sentForOther = null;
        var otherFeatures = new FeatureCollection();
        var unrelated = new object();
        test.User.Features.Set(unrelated);

        // Act
        var failed = await Record.ExceptionAsync(() => test.SaveAsync(test.Entry with { Title = new string('x', 257) }));
        var (entriesAfterFailure, statesAfterFailure) =
            (await test.Host.ReadEntriesAsync(test.User), await test.Host.ReadRssStatesAsync(test.User));
        var outcome = await test.SaveAsync(test.Entry);
        var (entries, states, otherStates) = (await test.Host.ReadEntriesAsync(test.User),
            await test.Host.ReadRssStatesAsync(test.User), await test.Host.ReadRssStatesAsync(other));
        await test.Host.Services.GetRequiredService<IFeatureChain<IFeedFeatureContext>>().AddFeaturesAsync(
            new OtherOwnerContext(new OtherOwnerSource(test.Id, test.Source.Kind, test.Source.Url, otherFeatures), test.Host.Services,
                other, async (validators, ct) =>
                {
                    sentForOther = validators;
                    using var response = RssResponse("Headline", "Excerpt");
                    return new(test.Source.Url, test.Source.Url, await response.Content.ReadAsByteArrayAsync(ct), null,
                        new(test.Source.Url.AbsoluteUri, response.Headers.ETag?.Tag, response.Content.Headers.LastModified));
                }), default);
        var otherRead = await otherFeatures.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
        var removed = await test.User.News.Subscriptions.RemoveAsync(test.Id);

        // Assert
        Assert.IsType<DbUpdateException>(failed);
        Assert.Empty(entriesAfterFailure);
        Assert.Empty(statesAfterFailure);
        Assert.NotNull(outcome);
        Assert.Equal(test.Entry.Key, Assert.Single(entries).Key);
        var state = Assert.Single(states);
        Assert.Equal((test.User.Id, test.Id, "\"v1\"", test.Read.CanonicalUrl.AbsoluteUri),
            (state.OwnerId, state.SubscriptionId, state.ETag, state.ValidatorUrl));
        Assert.Empty(otherStates);
        // Another owner reading the same source ID gets no saved validators.
        Assert.Null(other.Feed(test.Id));
        Assert.Null(sentForOther);
        Assert.False(otherRead.NotModified);
        // Removing the feed drops its provider state but keeps its entries until it's read again.
        Assert.True(removed);
        Assert.Empty(await test.Host.ReadRssStatesAsync(test.User));
        Assert.Single(await test.Host.ReadEntriesAsync(test.User));
        Assert.True(test.Source.ChangeToken.HasChanged);
        Assert.Same(test.Source, test.User.Feed(test.Id));
        Assert.Empty(await test.User.ReadFeedsAsync(default));
        Assert.Null(await test.User.ReadFeedAsync(test.Id, default));
        Assert.Same(unrelated, test.User.Features.Get<object>());
    }

    [PostgresFact]
    public async Task SignInsChangeAFeedsValidatorsAndBindingAndRenamingRebindsIt()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        const string privateFeed = "https://private.example/feed";
        var calls = 0;
        string? sent = null;
        host.Respond = request =>
        {
            if (request.RequestUri!.AbsoluteUri == privateFeed)
            {
                sent = request.Headers.Authorization?.Parameter;
                return RssResponse("Headline", "Excerpt");
            }
            calls++;
            return calls == 2
                ? Validated(request, new HttpResponseMessage(HttpStatusCode.NotModified))
                : Unvalidated(request, RssResponse("Headline", "Excerpt"));
        };
        var user = await host.OpenAsync("reader");
        var id = await host.FollowAsync(user, FeedUrl, "reader");
        var signedIn = await host.FollowAsync(user, privateFeed, "private");
        var initial = await ReadAsync(user, id);
        await using (var db = new OwnerContexts(host.Factory).CreateDbContext(user.Id))
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.ApplyFeedStateAsync(initial.StateUpdate, complete: true, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        var unchanged = await ReadAsync(user, id);
        var source = await SourceAsync(user, id);
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync(), view => view.Id == id);
        Assert.Equal(NewsEditResult.Updated, await user.News.Subscriptions.EditAsync(id, feed.Version, "Renamed", null, false));
        Assert.NotNull(await user.News.CredentialSettings.SaveAsync(signedIn, NewsCredentialUse.Feed, "https://private.example",
            new(NewsCredentialScheme.Bearer, null, "test-feed-token"), default));
        var connected = await SourceAsync(user, signedIn);
        var connectedRead = await connected.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);

        // Act
        Assert.NotNull(await user.News.CredentialSettings.SaveAsync(id, NewsCredentialUse.Article, Origin,
            new(NewsCredentialScheme.Bearer, null, "test-article-token"), default));
        var full = await ReadAsync(user, id);
        var revoked = await user.News.CredentialSettings.RevokeAsync(signedIn, NewsCredentialUse.Feed, default);

        // Assert
        Assert.Equal((true, initial.CanonicalUrl), (unchanged.NotModified, unchanged.CanonicalUrl));
        Assert.NotNull(unchanged.StateUpdate);
        Assert.True(source.ChangeToken.HasChanged);
        Assert.Equal("Renamed", (await SourceAsync(user, id)).Title);
        Assert.Equal(Guid.Empty, Assert.Single(await host.ReadRssStatesAsync(user), state => state.SubscriptionId == id).CredentialRevision);
        Assert.Equal(initial.Entries, full.Entries);
        Assert.False(full.NotModified);
        Assert.Equal(3, calls);
        // A feed sign-in is sent with the feed's read, and revoking it unbinds the feed's entries.
        Assert.Single(connectedRead.Entries!);
        Assert.Equal("test-feed-token", sent);
        Assert.True(revoked);
        Assert.True(connected.ChangeToken.HasChanged);
        Assert.Null((await SourceAsync(user, signedIn)).Features.Get<IFeedEntriesFeature>());
    }

    private static HttpResponseMessage Validated(HttpRequestMessage request, HttpResponseMessage response)
    {
        Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
        return response;
    }

    private static HttpResponseMessage Unvalidated(HttpRequestMessage request, HttpResponseMessage response)
    {
        Assert.Empty(request.Headers.IfNoneMatch);
        return response;
    }

    private static async Task<IFeedSource> SourceAsync(ITayOsUser user, Guid id) =>
        Assert.IsAssignableFrom<IFeedSource>(await user.ReadFeedAsync(id, default));

    private static async Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(ITayOsUser user, Guid id) =>
        await (await SourceAsync(user, id)).Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);

    /// <summary>A followed feed read once, with a refresh claimed so its entries can be saved.</summary>
    private sealed class SavedFeed : IAsyncDisposable
    {
        public NewsPostgresHost Host { get; private init; } = null!;
        public ITayOsUser User { get; private set; } = null!;
        public Guid Id { get; private set; }
        public IFeedSource Source { get; private set; } = null!;
        public FeedRead<FeedItem, FeedMetadata> Read { get; private set; } = null!;
        public FeedItem Entry => Assert.Single(Read.Entries!);
        private NewsRefreshFence _fence = null!;

        public static async Task<SavedFeed> CreateAsync(PostgresFixture postgres)
        {
            var test = new SavedFeed { Host = await NewsPostgresHost.CreateAsync(postgres) };
            try
            {
                test.Host.Respond = _ => RssResponse("Headline", "Excerpt");
                test.User = await test.Host.OpenAsync("reader");
                test.Id = await test.Host.FollowAsync(test.User, FeedUrl, "reader");
                test.Source = await SourceAsync(test.User, test.Id);
                test.Read = await test.Source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
                Assert.NotNull(test.Read.StateUpdate);
                test._fence = await test.Host.ClaimRefreshAsync(test.User);
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        public Task<NewsRefreshOutcome?> SaveAsync(FeedItem item) => Host.Store<INewsRefreshStore>(User).SaveAsync(_fence, Id,
            new(Read.StateUpdate, [item], new Dictionary<string, SourceArticle>(), null, false), default);

        public ValueTask DisposeAsync() => Host?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private sealed record OtherOwnerSource(Guid Id, FeedSourceKind Kind, Uri Url, IFeatureCollection Features) : IFeedSource
    {
        public string Title => Url.Host;
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => Microsoft.Extensions.FileProviders.NullChangeToken.Singleton;
    }

    private sealed record OtherOwnerContext(IFeedSource Host, IServiceProvider Services, ITayOsUser User,
        Func<FeedValidators?, CancellationToken, Task<FeedResponse>> Fetch) : IFeedFeatureContext
    {
        public Guid OwnerId => User.Id;
        public Guid CredentialRevision => Guid.Empty;
        public bool CredentialRequired => false;
        public IFeedCredential? Credential => null;
        public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) => Fetch(validators, ct);
    }
}
