using Microsoft.AspNetCore.Http.Features;
using System.Text;
using System.Text.Json;
using TayOs.Models;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsCredentialStoreTests(PostgresFixture postgres)
{
    private const string Token = "synthetic-fixture-grant";
    private const string Origin = "https://publisher.example.test:8443";
    private const string RevokedExcerptReason =
        "The saved credentials for this source were revoked, so News shows the feed excerpt.";
    private static readonly NewsCredentialInput Input = new(NewsCredentialScheme.Bearer, null, Token);

    [PostgresFact]
    public async Task ASignInIsStoredProtectedAndOnlyItsOwnerCanReadItForItsUseAndOriginOrConsentForIt()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var (alice, bob, subscription) = await SignedInAsync(host);
        var revision = await RevisionAsync(host, alice, subscription);

        // Act
        var reads = await Task.WhenAll(
            Read(alice, NewsCredentialUse.Article, Origin),
            Read(bob, NewsCredentialUse.Article, Origin),
            Read(alice, NewsCredentialUse.Feed, Origin),
            Read(alice, NewsCredentialUse.Article, "https://publisher.example.test"));
        var savedByBob = await bob.News.CredentialSettings.SaveAsync(subscription, NewsCredentialUse.Article, Origin, Input, default);
        var consentedByBob = await bob.News.CredentialSettings.SetConsentAsync(subscription, Origin, true, default);
        var listedForBob = await bob.News.CredentialSettings.ListAsync(default);
        var beforeConsent = Assert.Single(await alice.News.CredentialSettings.ListAsync(default));
        var consented = await alice.News.CredentialSettings.SetConsentAsync(subscription, Origin, true, default);
        var allowed = Assert.Single(await alice.News.CredentialSettings.ListAsync(default)).AllowRemoteArticleText;
        var withdrawn = await alice.News.CredentialSettings.SetConsentAsync(subscription, Origin, false, default);

        // Assert
        Assert.Collection(reads, read => Assert.Equal(Input, read), Assert.Null, Assert.Null, Assert.Null);
        Assert.Equal((null, false), (savedByBob, consentedByBob));
        Assert.Empty(listedForBob);
        Assert.Equal((NewsCredentialStatus.Connected, false), (beforeConsent.Status, beforeConsent.AllowRemoteArticleText));
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(beforeConsent));
        var stored = Assert.Single(await ProtectedCredentialsAsync(host, alice));
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(Assert.IsType<byte[]>(stored)));
        Assert.Equal((true, true, true), (consented, allowed, withdrawn));
        Assert.False(Assert.Single(await alice.News.CredentialSettings.ListAsync(default)).AllowRemoteArticleText);

        Task<NewsCredentialInput?> Read(ITayOsUser user, NewsCredentialUse use, string origin) =>
            host.Store<INewsFetchCredentials>(user).ReadForFetchAsync(subscription, revision, use, origin, default);
    }

    [PostgresFact]
    public async Task RevokingASignInDeletesItsSecretReturnsItsArticlesToTheExcerptAndCancelsItsReadInProgress()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        await host.StartWorkerAsync();
        var (alice, bob, subscription) = await SignedInAsync(host);
        var revision = await RevisionAsync(host, alice, subscription);
        await host.InsertEntryAsync(alice, subscription, new("article", Url: Origin + "/story", Excerpt: "Public feed excerpt.",
            ArticleStatus: ArticleAvailability.FullArticle, ArticleText: "Synthetic subscribers-only article.",
            CredentialOrigin: Origin));
        const string privateFeed = "https://private.example.test/feed.xml";
        var reading = await host.FollowAsync(alice, privateFeed, "Private");
        Assert.NotNull(await alice.News.CredentialSettings.SaveAsync(reading, NewsCredentialUse.Feed, privateFeed, Input, default));
        var connected = Assert.IsAssignableFrom<IFeedSource>(await alice.ReadFeedAsync(reading, default));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RespondAsync = async (request, ct) =>
        {
            if (request.RequestUri!.AbsoluteUri != privateFeed)
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotModified);
            await using var registration = ct.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The read was not cancelled.");
        };
        var run = host.RefreshAsync(alice, "revoked-read");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        var revokedByBob = await bob.News.CredentialSettings.RevokeAsync(subscription, NewsCredentialUse.Article, default);
        var revokedArticle = await alice.News.CredentialSettings.RevokeAsync(subscription, NewsCredentialUse.Article, default);
        var revokedFeed = await alice.News.CredentialSettings.RevokeAsync(reading, NewsCredentialUse.Feed, default);

        // Assert
        Assert.Equal((false, true, true), (revokedByBob, revokedArticle, revokedFeed));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True((await run).IsTerminal);
        Assert.Equal(Token, Assert.Single(host.Http.Requests,
            request => request.RequestUri!.AbsoluteUri == privateFeed).Headers.Authorization?.Parameter);
        Assert.True(connected.ChangeToken.HasChanged);
        var disconnected = Assert.IsAssignableFrom<IFeedSource>(await alice.ReadFeedAsync(reading, default));
        Assert.Null(disconnected.Features.Get<IFeedEntriesFeature>());
        Assert.All(await ProtectedCredentialsAsync(host, alice), Assert.Null);
        Assert.Null(await host.Store<INewsFetchCredentials>(alice)
            .ReadForFetchAsync(subscription, revision, NewsCredentialUse.Article, Origin, default));
        Assert.Equal([new SavedArticle("article", "Public feed excerpt.", null, (int)ArticleAvailability.FeedExcerptOnly,
            RevokedExcerptReason)], await host.ReadArticlesAsync(alice));
    }

    private static async Task<(ITayOsUser Alice, ITayOsUser Bob, Guid Subscription)> SignedInAsync(NewsPostgresHost host)
    {
        var alice = await host.OpenAsync("alice");
        var bob = await host.OpenAsync("bob");
        var subscription = await host.FollowAsync(alice, "https://feeds.example.test/fixture.xml", "Fixture");
        Assert.NotNull(await alice.News.CredentialSettings.SaveAsync(subscription, NewsCredentialUse.Article, Origin, Input, default));
        return (alice, bob, subscription);
    }

    private static async Task<Guid> RevisionAsync(NewsPostgresHost host, ITayOsUser user, Guid subscription) =>
        Assert.IsType<NewsRefreshState>(await host.Store<INewsRefreshStore>(user).ReadAsync(subscription, default))
            .CredentialRevision;

    private static async Task<List<byte[]?>> ProtectedCredentialsAsync(NewsPostgresHost host, ITayOsUser user)
    {
        await using var db = new OwnerContexts(host.Factory).CreateDbContext(user.Id);
        return await db.Database.SqlQuery<byte[]?>($"""
            SELECT "ProtectedCredential" AS "Value" FROM news.credentials WHERE "OwnerId" = {user.Id}
            """).ToListAsync();
    }
}
