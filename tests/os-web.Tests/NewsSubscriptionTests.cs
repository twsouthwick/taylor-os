using System.Net;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Fakes;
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
    public async Task SubscriptionValidationAndOpmlConfirmationUseCanonicalUrlsAndOwnerScope()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateContextFactory();
        using var services = TestFeedSources.Services();
        NewsSubscriptions subscriptions(Guid owner) => new(new NewsSubscriptionStore(new OwnerContexts(factory).For(owner)),
            TestFeedSources.Binder(owner, fetcher, services),
            new NewsOpmlListStore(new OwnerContexts(factory).For(owner), TimeProvider.System), TestUsers.User(owner));
        var owners = new AppUserStore(factory, TimeProvider.System);
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);

        var concurrent = await Task.WhenAll(subscriptions(alice).AddAsync(Feed),
            subscriptions(alice).AddAsync("HTTPS://feeds.example:443/feed.xml#fragment"));
        Assert.Single(concurrent, result => result);
        var aliceFeed = Assert.Single(await subscriptions(alice).ListAsync());
        Assert.Equal("Synthetic feed", aliceFeed.Title);
        Assert.Equal("https://publisher.example/", aliceFeed.SiteUrl);
        Assert.Null(aliceFeed.LastSuccessfulRefreshAtUtc);

        Assert.Empty(await subscriptions(bob).ListAsync());
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));
        var preview = await subscriptions(bob).PreviewAsync(file);
        Assert.Equal(ImportDisposition.New, preview.Rows[0].Disposition);
        Assert.Empty(await subscriptions(bob).ListAsync());
        Assert.Equal(1, await subscriptions(bob).ConfirmAsync(preview));
        Assert.Equal(0, await subscriptions(bob).ConfirmAsync(preview));
        Assert.Equal("Reading", Assert.Single(await subscriptions(bob).ListAsync()).Group);

        Assert.Equal(NewsEditResult.Updated,
            await subscriptions(alice).EditAsync(aliceFeed.Id, aliceFeed.Version, " Renamed ", " Weekend ", true));
        var updated = Assert.Single(await subscriptions(alice).ListAsync());
        Assert.Equal("Renamed", updated.Title);
        Assert.Equal("Weekend", updated.Group);
        Assert.True(updated.IsPaused);
    }

    [PostgresFact]
    public async Task NewsTabShowsPreviewAndOnlyPersistsOnConfirmation()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateContextFactory();
        using var services = TestFeedSources.Services();
        NewsSubscriptions subscriptions(Guid owner) => new(new NewsSubscriptionStore(new OwnerContexts(factory).For(owner)),
            TestFeedSources.Binder(owner, fetcher, services),
            new NewsOpmlListStore(new OwnerContexts(factory).For(owner), TimeProvider.System), TestUsers.User(owner));
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);

        await using var context = new BunitContext();
        context.AddDashboardShell();
        NewsRefreshTests.AddQueueServices(context.Services, factory);
        context.Services.AddSingleton(fetcher);
        context.Services.AddPaneViews();
        context.Services.AddSingleton<INewsDigestRuns, UnexpectedNewsDigestStart>();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        context.BindCurrentUser(owner);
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
        Assert.Empty(await subscriptions(owner).ListAsync());

        tab.FindAll("button").Single(button => button.TextContent == "Cancel import").Click();
        Assert.DoesNotContain("OPML preview", tab.Markup);
        Assert.Empty(await subscriptions(owner).ListAsync());

        tab.FindComponent<InputFile>().UploadFiles(file);
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));
        tab.FindAll("button").Single(button => button.TextContent == "Confirm import").Click();
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".feed-row")));
        tab.Find(".feed-row").Click();
        tab.WaitForAssertion(() => Assert.Contains("Last successful refresh: Never", tab.Markup));
        Assert.Equal("Reading", Assert.Single(await subscriptions(owner).ListAsync()).Group);
    }

    [PostgresFact]
    public async Task AddingAUrlThatPermanentlyRedirectsToAFollowedFeedIsADuplicate()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        using var fetcher = NewsFeedTests.FakeFetcher(url => url.Host == "old.example"
            ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(Feed) } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RssFixture) });
        var factory = database.CreateContextFactory();
        using var services = TestFeedSources.Services();
        NewsSubscriptions subscriptions(Guid owner) => new(new NewsSubscriptionStore(new OwnerContexts(factory).For(owner)),
            TestFeedSources.Binder(owner, fetcher, services),
            new NewsOpmlListStore(new OwnerContexts(factory).For(owner), TimeProvider.System), TestUsers.User(owner));
        var owners = new AppUserStore(factory, TimeProvider.System);
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);

        Assert.True(await subscriptions(alice).AddAsync(Feed));
        Assert.False(await subscriptions(alice).AddAsync("https://old.example/feed"));
        Assert.Equal(Feed, Assert.Single(await subscriptions(alice).ListAsync()).FeedUrl);

        // Subscribing by the old address saves the redirect target, so the new address is a duplicate.
        Assert.True(await subscriptions(bob).AddAsync("https://old.example/feed"));
        Assert.False(await subscriptions(bob).AddAsync(Feed));
        Assert.Equal(Feed, Assert.Single(await subscriptions(bob).ListAsync()).FeedUrl);
    }

    private const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    private static PublicHttpFetcher CreateFetcher() => NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(RssFixture)
    });
}
