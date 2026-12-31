using System.Net;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using TayOs.Services.News;
using Xunit;
using static TayOs.News.Tests.NewsSourceTestHost;

namespace TayOs.News.Tests;

[Trait("Category", "Unit")]
public sealed class NewsSubscriptionsTests
{
    private const string Opml = """
        <opml version="2.0"><body><outline text="Reading">
            <outline xmlUrl="https://feeds.example/feed.xml"/>
            <outline xmlUrl="https://feeds.example/feed.xml#repeat"/>
            <outline xmlUrl="http://127.0.0.1/feed.xml"/>
        </outline></body></opml>
        """;

    [Fact]
    public async Task AddingAFeedFollowsItsCanonicalAddressOnceWithTheFeedsMetadata()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        var subscriptions = user.News.Subscriptions;

        // Act
        var first = await subscriptions.AddAsync(FeedUrl);
        var again = await subscriptions.AddAsync("HTTPS://feeds.example:443/feed.xml#fragment");

        // Assert
        Assert.NotNull(first);
        Assert.Null(again);
        var feed = Assert.Single(await subscriptions.ListAsync());
        Assert.Equal((first.Value, FeedUrl, "Synthetic feed", "https://publisher.example/"),
            (feed.Id, feed.FeedUrl, feed.Title, feed.SiteUrl));
        Assert.Null(feed.LastSuccessfulRefreshAtUtc);
    }

    [Fact]
    public async Task ALoopbackFeedAddressIsRejectedBeforeAnyRequest()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, stores) = await test.OpenAsync();

        // Act
        var validate = await Record.ExceptionAsync(() => user.News.FeedValidator.ValidateFeedAsync("http://127.0.0.1/feed", default));
        var add = await Record.ExceptionAsync(() => user.News.Subscriptions.AddAsync("http://127.0.0.1/feed"));

        // Assert
        Assert.IsType<FeedInputException>(validate);
        Assert.IsType<FeedInputException>(add);
        Assert.Empty(test.Http.Requests);
        Assert.Empty(await stores.Feeds.ListFollowedAsync(default));
    }

    [Fact]
    public async Task AnOpmlPreviewClassifiesRowsWithoutFollowingFeeds()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        var subscriptions = user.News.Subscriptions;
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));

        // Act
        var preview = await subscriptions.PreviewAsync(file);

        // Assert
        Assert.Equal([ImportDisposition.New, ImportDisposition.Duplicate, ImportDisposition.Rejected],
            preview.Rows.Select(row => row.Disposition));
        Assert.Equal(user.Id, preview.OwnerId);
        Assert.Empty(await subscriptions.ListAsync());
    }

    [Fact]
    public async Task ConfirmingAnOpmlPreviewFollowsItsNewFeed()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        var subscriptions = user.News.Subscriptions;
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));
        var preview = await subscriptions.PreviewAsync(file);

        // Act
        var confirmed = await subscriptions.ConfirmAsync(preview);

        // Assert
        var feed = Assert.Single(await subscriptions.ListAsync());
        Assert.Equal((Assert.Single(confirmed), FeedUrl, "Reading"), (feed.Id, feed.FeedUrl, feed.Group));
    }

    [Fact]
    public async Task ConfirmingAnOpmlPreviewAgainDoesNotFollowAnotherFeed()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        var subscriptions = user.News.Subscriptions;
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));
        var preview = await subscriptions.PreviewAsync(file);
        var original = Assert.Single(await subscriptions.ConfirmAsync(preview));

        // Act
        var repeated = await subscriptions.ConfirmAsync(preview);

        // Assert
        Assert.Empty(repeated);
        Assert.Equal(original, Assert.Single(await subscriptions.ListAsync()).Id);
    }

    [Fact]
    public async Task AnOpmlPreviewMarksFeedsTheOwnerAlreadyFollowsAsDuplicates()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync(stores => stores.Feeds.Seed(FeedUrl, "Already followed"));
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));

        // Act
        var preview = await user.News.Subscriptions.PreviewAsync(file);

        // Assert
        Assert.Equal((ImportDisposition.Duplicate, "You already follow this URL."), (preview.Rows[0].Disposition, preview.Rows[0].Reason));
        Assert.Empty(await user.News.Subscriptions.ConfirmAsync(preview));
    }

    [Fact]
    public async Task AnotherOwnersPreviewCannotBeConfirmed()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (alice, _) = await test.OpenAsync();
        var (bob, bobStores) = await test.OpenAsync();
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Opml));
        var preview = await alice.News.Subscriptions.PreviewAsync(file);

        // Act
        var confirm = await Record.ExceptionAsync(() => bob.News.Subscriptions.ConfirmAsync(preview));

        // Assert
        Assert.IsType<InvalidOperationException>(confirm);
        Assert.Empty(await bobStores.Feeds.ListFollowedAsync(default));
    }

    [Fact]
    public async Task EditingAFeedTrimsItsNameAndGroupAndPausesIt()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(stores => id = stores.Feeds.Seed(FeedUrl, "Original"));
        var subscriptions = user.News.Subscriptions;
        var feed = Assert.Single(await subscriptions.ListAsync());

        // Act
        var result = await subscriptions.EditAsync(id, feed.Version, " Renamed ", " Weekend ", true);

        // Assert
        Assert.Equal(NewsEditResult.Updated, result);
        var updated = Assert.Single(await subscriptions.ListAsync());
        Assert.Equal(("Renamed", "Weekend", true), (updated.Title, updated.Group, updated.IsPaused));
    }

    [Fact]
    public async Task AnEmptyFeedNameIsRejectedWithoutSaving()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(stores => id = stores.Feeds.Seed(FeedUrl, "Original"));
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());

        // Act
        var edit = await Record.ExceptionAsync(() => user.News.Subscriptions.EditAsync(id, feed.Version, "  ", null, false));

        // Assert
        Assert.IsType<FeedInputException>(edit);
        Assert.Equal("Original", Assert.Single(await user.News.Subscriptions.ListAsync()).Title);
    }

    [Fact]
    public async Task AddingAUrlThatPermanentlyRedirectsToAFollowedFeedIsADuplicate()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.Host == "old.example"
            ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(FeedUrl) } }
            : Rss());
        var (alice, _) = await test.OpenAsync();
        var (bob, _) = await test.OpenAsync();
        Assert.NotNull(await alice.News.Subscriptions.AddAsync(FeedUrl));
        Assert.NotNull(await bob.News.Subscriptions.AddAsync("https://old.example/feed"));

        // Act
        var aliceOld = await alice.News.Subscriptions.AddAsync("https://old.example/feed");
        var bobNew = await bob.News.Subscriptions.AddAsync(FeedUrl);

        // Assert
        Assert.Null(aliceOld);
        Assert.Null(bobNew);
        Assert.Equal(FeedUrl, Assert.Single(await alice.News.Subscriptions.ListAsync()).FeedUrl);
        // Following by the old address saves the redirect target.
        Assert.Equal(FeedUrl, Assert.Single(await bob.News.Subscriptions.ListAsync()).FeedUrl);
    }

    [Fact]
    public async Task UploadingAnOpmlFileShowsItsPreviewWithoutFollowingFeeds()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        await using var context = new BunitContext();
        var tab = RenderSources(context, user);
        tab.WaitForAssertion(() => Assert.Contains("You don't follow any feeds yet", tab.Markup));
        var file = InputFileContent.CreateFromText(Opml, "reading.opml");

        // Act
        tab.FindComponent<InputFile>().UploadFiles(file);

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Destination blocked", tab.Markup));
        Assert.Contains("1 new, 1 duplicate", tab.Markup);
        Assert.Empty(await user.News.Subscriptions.ListAsync());
    }

    [Theory]
    [InlineData("Cancel import", false)]
    [InlineData("Confirm import", true)]
    public async Task ClosingAnOpmlPreviewFollowsItsFeedOnlyWhenConfirmed(string action, bool confirmed)
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();
        await using var context = new BunitContext();
        var tab = RenderSources(context, user);
        tab.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(Opml, "reading.opml"));
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));

        // Act
        tab.FindAll("button").Single(button => button.TextContent == action).Click();

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("OPML preview", tab.Markup);
            Assert.Equal(confirmed ? 1 : 0, tab.FindAll(".feed-row").Count);
        });
        var feeds = await user.News.Subscriptions.ListAsync();
        Assert.Equal(confirmed ? new[] { "Reading" } : [], feeds.Select(feed => feed.Group));
    }

    private static IRenderedComponent<NewsSourcesSettingsTab> RenderSources(BunitContext context, ITayOsUser user)
    {
        context.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        context.UseNewsUser(user);
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, user.Id.ToString()));
        return context.Render<NewsSourcesSettingsTab>(parameters => parameters.Add(p => p.Title, "News sources")
            .Add(p => p.Context, new PaneViewContext([], null, default, default)));
    }
}
