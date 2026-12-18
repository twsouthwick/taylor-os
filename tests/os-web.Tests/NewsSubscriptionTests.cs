using System.Net;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsSubscriptionTests(PostgresFixture postgres)
{
    private const string Feed = "https://feeds.example/feed.xml";
    private const string Opml = """
        <opml version="2.0"><body><outline text="Reading">
            <outline xmlUrl="https://feeds.example/feed.xml"/>
            <outline xmlUrl="https://feeds.example/feed.xml#repeat"/>
            <outline xmlUrl="http://127.0.0.1/feed.xml"/>
        </outline></body></opml>
        """;

    [PostgresFact]
    public async Task SubscriptionWritesAndDuplicateChecksAreOwnerScoped()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateContextFactory();
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System), fetcher,
            new NewsOpmlListStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System));
        var owners = new AppUserStore(factory, TimeProvider.System);
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);

        var concurrent = await Task.WhenAll(subscriptions.AddAsync(alice, Feed),
            subscriptions.AddAsync(alice, "HTTPS://feeds.example:443/feed.xml#fragment"));
        Assert.Single(concurrent, result => result);
        var aliceFeed = Assert.Single(await subscriptions.ListAsync(alice));
        Assert.Equal("Synthetic feed", aliceFeed.Title);
        Assert.Equal("https://publisher.example/", aliceFeed.SiteUrl);
        Assert.Null(aliceFeed.LastSuccessfulRefreshAtUtc);

        Assert.Empty(await subscriptions.ListAsync(bob));
        Assert.Equal(NewsEditResult.Missing, await subscriptions.EditAsync(bob, aliceFeed.Id, aliceFeed.Version, "wrong owner", null, true));
        Assert.False(await subscriptions.RemoveAsync(bob, aliceFeed.Id));
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));
        var preview = await subscriptions.PreviewAsync(bob, file);
        Assert.Equal(ImportDisposition.New, preview.Rows[0].Disposition);
        await Assert.ThrowsAsync<InvalidOperationException>(() => subscriptions.ConfirmAsync(alice, preview));
        Assert.Empty(await subscriptions.ListAsync(bob));
        Assert.Equal(1, await subscriptions.ConfirmAsync(bob, preview));
        Assert.Equal(0, await subscriptions.ConfirmAsync(bob, preview));
        Assert.Equal("Reading", Assert.Single(await subscriptions.ListAsync(bob)).Group);

        Assert.Equal(NewsEditResult.Updated,
            await subscriptions.EditAsync(alice, aliceFeed.Id, aliceFeed.Version, " Renamed ", " Weekend ", true));
        var updated = Assert.Single(await subscriptions.ListAsync(alice));
        Assert.Equal("Renamed", updated.Title);
        Assert.Equal("Weekend", updated.Group);
        Assert.True(updated.IsPaused);
        Assert.True(await subscriptions.RemoveAsync(alice, aliceFeed.Id));
        Assert.Empty(await subscriptions.ListAsync(alice));
        Assert.Single(await subscriptions.ListAsync(bob));
    }

    [PostgresFact]
    public async Task NewsTabShowsPreviewAndOnlyPersistsOnConfirmation()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateContextFactory();
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System), fetcher,
            new NewsOpmlListStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System));
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);

        await using var context = new BunitContext();
        NewsRefreshTests.AddQueueServices(context.Services, factory);
        context.Services.AddSingleton(fetcher);
        context.Services.AddPaneViews();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var panes = context.Services.GetRequiredService<PaneViewManager>();
        var tab = context.Render<DashboardShell>(parameters => parameters
            .Add(p => p.Tabs, panes.Compose(new PaneViewContext([], null, default, default)))
            .Add(p => p.DefaultTabId, "news"));
        tab.WaitForAssertion(() => Assert.NotEmpty(tab.FindAll("nav[aria-label='News navigation'] .pane-rail-item")));
        tab.FindAll("nav[aria-label='News navigation'] .pane-rail-item").Single(item => item.TextContent.Contains("Subscriptions")).Click();
        tab.WaitForAssertion(() => Assert.Contains("You don't follow any feeds yet", tab.Markup));

        var file = InputFileContent.CreateFromText(Opml, "reading.opml");
        tab.FindComponent<InputFile>().UploadFiles(file);
        tab.WaitForAssertion(() => Assert.Contains("Destination blocked", tab.Markup));
        Assert.Contains("1 new, 1 duplicate", tab.Markup);
        Assert.Empty(await subscriptions.ListAsync(owner));

        tab.FindAll("button").Single(button => button.TextContent == "Cancel import").Click();
        Assert.DoesNotContain("OPML preview", tab.Markup);
        Assert.Empty(await subscriptions.ListAsync(owner));

        tab.FindComponent<InputFile>().UploadFiles(file);
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));
        tab.FindAll("button").Single(button => button.TextContent == "Confirm import").Click();
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".feed-row")));
        tab.Find(".feed-row").Click();
        tab.WaitForAssertion(() => Assert.Contains("Last successful refresh: Never", tab.Markup));
        Assert.Equal("Reading", Assert.Single(await subscriptions.ListAsync(owner)).Group);
    }

    [PostgresFact]
    public async Task StaleEditFromAnotherTabIsRejectedWithoutOverwritingTheNewerChange()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateContextFactory();
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System), fetcher,
            new NewsOpmlListStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System));
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        Assert.True(await subscriptions.AddAsync(owner, Feed));

        // Two tabs open the same edit form, starting from the same version.
        var opened = Assert.Single(await subscriptions.ListAsync(owner));
        Assert.Equal(NewsEditResult.Updated,
            await subscriptions.EditAsync(owner, opened.Id, opened.Version, "Renamed in tab A", null, false));
        Assert.Equal(NewsEditResult.Conflict,
            await subscriptions.EditAsync(owner, opened.Id, opened.Version, opened.Title, null, true));

        var current = Assert.Single(await subscriptions.ListAsync(owner));
        Assert.Equal(("Renamed in tab A", false), (current.Title, current.IsPaused));
        Assert.NotEqual(opened.Version, current.Version);
        Assert.Equal(NewsEditResult.Updated,
            await subscriptions.EditAsync(owner, current.Id, current.Version, current.Title, null, true));
        Assert.True(Assert.Single(await subscriptions.ListAsync(owner)).IsPaused);
    }

    [PostgresFact]
    public async Task AddingAUrlThatPermanentlyRedirectsToAFollowedFeedIsADuplicate()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = NewsFeedTests.FakeFetcher(url => url.Host == "old.example"
            ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(Feed) } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RssFixture) });
        var factory = database.CreateContextFactory();
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System), fetcher,
            new NewsOpmlListStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System));
        var owners = new AppUserStore(factory, TimeProvider.System);
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);

        Assert.True(await subscriptions.AddAsync(alice, Feed));
        Assert.False(await subscriptions.AddAsync(alice, "https://old.example/feed"));
        Assert.Equal(Feed, Assert.Single(await subscriptions.ListAsync(alice)).FeedUrl);

        // Subscribing by the old address saves the redirect target, so the new address is a duplicate.
        Assert.True(await subscriptions.AddAsync(bob, "https://old.example/feed"));
        Assert.False(await subscriptions.AddAsync(bob, Feed));
        Assert.Equal(Feed, Assert.Single(await subscriptions.ListAsync(bob)).FeedUrl);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WrappedTransientDatabaseFailureShowsARetryableError()
    {
        await using var context = new BunitContext();
        var factory = Substitute.For<IDbContextFactory<TayOsDbContext>>();
        // EF surfaces this shape when a transient provider failure has no retry strategy.
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.", new SyntheticDbException()));
        NewsRefreshTests.AddQueueServices(context.Services, factory);
        context.Services.AddSingleton(CreateFetcher());
        context.Services.AddPaneViews();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));

        var tab = context.Render<NewsTab>(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() => Assert.Contains("Unable to access subscriptions. Try again.", tab.Find("[role=alert]").TextContent));
        Assert.Single(tab.FindAll("button"), button => button.TextContent == "Retry loading subscriptions");
    }

    private const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    private static PublicHttpFetcher CreateFetcher() => NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(RssFixture)
    });

    private sealed class SyntheticDbException() : System.Data.Common.DbException("Synthetic transient failure.");
}
