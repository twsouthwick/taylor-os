using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Panes.Tests.News;

[Trait("Category", "Unit")]
public sealed class NewsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly NewsSubscriptionView Daily = new(Guid.NewGuid(), "https://feeds.example/daily.xml", "Daily feed",
        "https://publisher.example/", "Reading", false, Now.AddHours(-1), null, 3);
    private static readonly NewsSubscriptionView Paused = new(Guid.NewGuid(), "https://feeds.example/paused.xml", "Paused feed",
        null, null, true, null, "The feed server returned HTTP 503.", 1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaderVisibilityFollowsRefreshedFeedSources(bool hasList)
    {
        // Arrange
        var user = FeedSourceUser(hasList);
        var visibility = Assert.IsType<UserFeatureRequirement>(new NewsPaneView().Visibility.Requirement);

        // Act
        var visible = await visibility.ReadAsync(user, new FakeFailures(), NullLogger.Instance, default);

        // Assert
        Assert.Equal(hasList, visible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsConfigurationFollowsRefreshedFeedSources(bool hasList)
    {
        // Arrange
        var user = FeedSourceUser(hasList);
        var section = new NewsSourcesSection();

        // Act
        var configured = await section.ConfiguredWhen.ReadAsync(user, new FakeFailures(), NullLogger.Instance, default);

        // Assert
        Assert.Equal(hasList, configured);
    }

    [Fact]
    public void SettingsSetupFollowsAFeedFromConnections()
    {
        // Arrange
        var reader = new NewsPaneView();
        var section = new NewsSourcesSection();
        var routes = new PaneRoutes([reader, new TayOs.Components.Panes.Settings.ConnectionsPaneView()]);

        // Act
        var action = section.SetupActions.Single();

        // Assert
        var setup = Assert.IsType<PaneButtonControl>(action).Button;
        Assert.Equal(("Follow a feed", routes.Href(ConnectionRoutes.Add("news")), true),
            (setup.Text, setup.Href, setup.SameTab));
        Assert.Null(routes.Match("news/setup"));
    }

    private static ITayOsUser FeedSourceUser(bool hasList)
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var refresh = Substitute.For<IUserFeedRefresh>();
        var list = Substitute.For<IFeedSource>();
        list.Kind.Returns(FeedSourceKind.Opml);
        refresh.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (hasList)
                features.SetKeyed("reading", list);
            else
                features.RemoveKeyed<IFeedSource>("reading");
            return Task.CompletedTask;
        });
        features.Set(refresh);
        return user;
    }

    [Fact]
    public async Task TheReaderListsTheOwnersStoriesWithoutSelectingOne()
    {
        // Arrange
        var store = StoryStore();
        await using var context = CreateContext(store);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal([OwnerId], store.Owners.Distinct());
        Assert.Equal("2 stories", tab.Shell().Badge);
        Assert.Equal("All stories", tab.SelectedRailItem().RailText());
        Assert.Equal(["Linked story", "Unlinked story"], tab.FindAll(".story-row__title").Select(title => title.TextContent));
        Assert.Contains("Select a story to read it.", tab.Markup);
    }

    [Fact]
    public async Task SelectingALinkedStoryShowsItsSavedArticleAndASafeLinkToTheSource()
    {
        // Arrange
        await using var context = CreateContext(StoryStore());
        var tab = Render(context);

        // Act
        await SelectStory(tab, "Linked story");

        // Assert
        var link = tab.Find(StoryActions + " a");
        Assert.Equal(("Open article", "https://publisher.example/a", "noreferrer", "_blank"),
            (link.TextContent, link.GetAttribute("href"), link.GetAttribute("rel"), link.GetAttribute("target")));
        Assert.Contains("Full article: Saved the full article.", Text(tab));
        Assert.Equal("Short excerpt", tab.Find(".news-excerpt").TextContent);
    }

    [Fact]
    public async Task SelectingAStoryWithoutALinkShowsThatTheArticleIsUnavailable()
    {
        // Arrange
        await using var context = CreateContext(StoryStore());
        var tab = Render(context);

        // Act
        await SelectStory(tab, "Unlinked story");

        // Assert
        Assert.Contains("Unavailable: The article has not been checked yet.", Text(tab));
        Assert.Empty(tab.FindAll(StoryActions));
    }

    [Fact]
    public async Task TheReaderLinksToSettingsInsteadOfManagingSubscriptions()
    {
        // Arrange
        await using var context = CreateContext(StoryStore());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("./connections/news", tab.Find("a[href='./connections/news']").GetAttribute("href"));
        Assert.Empty(tab.FindAll(".feed-row, .news-add-form, .news-opml-form, .news-publishers"));
        Assert.DoesNotContain(tab.RailItems(), item => item.TextContent.Contains("Subscriptions"));
    }

    [Fact]
    public async Task SettingsListsSubscriptionsWithTheirStatusAndRefreshFailures()
    {
        // Arrange
        await using var context = CreateContext(StoryStore());
        var sources = RenderSettings(context);

        // Act
        await SelectFeed(sources, "Paused feed");

        // Assert
        Assert.Empty(sources.FindAll(".story-row"));
        var rows = sources.FindAll(".feed-row").ToArray();
        Assert.Contains(rows, row => row.TextContent.Contains("Daily feed") && row.TextContent.Contains("Active") && row.TextContent.Contains("Reading"));
        Assert.Contains(rows, row => row.TextContent.Contains("Paused feed") && row.TextContent.Contains("Paused")
            && row.TextContent.Contains("Last refresh failed"));
        Assert.Contains("Last successful refresh: Never", Text(sources));
        Assert.Contains("Last refresh failed: The feed server returned HTTP 503.", Text(sources));
    }

    [Fact]
    public async Task SelectingAFeedInSettingsShowsItsGroup()
    {
        // Arrange
        await using var context = CreateContext(StoryStore());
        var sources = RenderSettings(context);

        // Act
        await SelectFeed(sources, "Daily feed");

        // Assert
        Assert.Contains("Group: Reading", Text(sources));
    }

    private static FakeSubscriptions StoryStore() => new([Daily, Paused],
    [
        new(Daily.Id, "a", "Linked story", "Daily feed", "https://publisher.example/a", "Short excerpt",
            ArticleAvailability.FullArticle, "Saved the full article."),
        new(Daily.Id, "b", "Unlinked story", "Daily feed", null, null, null, null)
    ]);

    [Fact]
    public async Task ComposesItsControlsIntoTheSharedShellRegions()
    {
        // Arrange
        await using var context = CreateContext(LinkedStoryStore());

        // Act
        var tab = RenderWatched(context, out _);

        // Assert
        Assert.Equal("News", tab.Shell().Title);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() == "Refresh feeds");
        Assert.Equal(PaneRegion.Rail, tab.RegionOf("news-views"));
        Assert.NotNull(tab.Find("nav[aria-label='News navigation']"));
        Assert.Empty(tab.RegionControlIds(PaneRegion.Top));
        Assert.Equal(["stories"], tab.RegionControlIds(PaneRegion.Main));
        Assert.Equal(["story-detail"], tab.RegionControlIds(PaneRegion.Detail));
    }

    [Fact]
    public async Task SelectingAStoryShowsItInTheDetail()
    {
        // Arrange
        await using var context = CreateContext(LinkedStoryStore());
        var tab = RenderWatched(context, out _);

        // Act
        await SelectStory(tab, "Linked story");

        // Assert
        Assert.Equal("Linked story", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task AReloadKeepsTheSelectedStory()
    {
        // Arrange
        var store = LinkedStoryStore();
        await using var context = CreateContext(store);
        var tab = RenderWatched(context, out var changes);
        await SelectStory(tab, "Linked story");

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));

        // Assert
        Assert.Equal([OwnerId, OwnerId], store.Listed);
        Assert.Equal("true", tab.Find(".story-row").GetAttribute("aria-current"));
        Assert.Equal("Linked story", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task TheGroupedDigestHasNoDetail()
    {
        // Arrange
        await using var context = CreateContext(LinkedStoryStore());
        var tab = RenderWatched(context, out _);
        await SelectStory(tab, "Linked story");

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Empty(tab.RegionControlIds(PaneRegion.Detail));
        Assert.Empty(tab.FindAll("article[aria-label]"));
        Assert.Equal(["grouped-digest"], tab.RegionControlIds(PaneRegion.Main));
        Assert.NotNull(tab.Find("[data-state=no-digest]"));
    }

    [Fact]
    public async Task TheGroupedDigestDoesNotLoadWhileClosed()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);

        // Act
        Render(context);

        // Assert
        Assert.Empty(reader.Owners);
    }

    [Fact]
    public async Task OpeningTheGroupedDigestLoadsIt()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);
        var tab = Render(context);

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Equal([OwnerId], reader.Owners);
        Assert.Equal(["grouped-digest"], tab.RegionControlIds(PaneRegion.Main));
        Assert.NotNull(tab.Find("[data-state=no-digest]"));
    }

    [Fact]
    public async Task ACompletedDigestJobDoesNotReloadAClosedGroupedDigest()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        await Navigate(tab, "All stories");

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, CompletedDigest()));

        // Assert
        Assert.Single(reader.Owners);
    }

    [Fact]
    public async Task ReopeningTheGroupedDigestReloadsIt()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        await Navigate(tab, "All stories");
        tab.Render(parameters => parameters.Add(p => p.Context, CompletedDigest()));

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Equal([OwnerId, OwnerId], reader.Owners);
    }

    [Fact]
    public async Task AFeedRailItemFiltersTheStoryList()
    {
        // Arrange
        await using var context = CreateContext(TwoFeedStore());
        var tab = Render(context);

        // Act
        await Navigate(tab, "Other feed");

        // Assert
        Assert.Equal(["Other story"], tab.FindAll(".story-row__title").Select(title => title.TextContent));
        Assert.Equal("Other feed", tab.SelectedRailItem().RailText());
    }

    [Fact]
    public async Task AllStoriesListsEveryFeedsStoriesAgain()
    {
        // Arrange
        await using var context = CreateContext(TwoFeedStore());
        var tab = Render(context);
        await Navigate(tab, "Other feed");

        // Act
        await Navigate(tab, "All stories");

        // Assert
        Assert.Equal(2, tab.FindAll(".story-row").Count);
        Assert.Equal("All stories", tab.SelectedRailItem().RailText());
    }

    private const string StoryActions = "[role=toolbar][aria-label='Story actions']";

    private static FakeSubscriptions LinkedStoryStore() => new([Daily], [new(Daily.Id, "a", "Linked story", Daily.Title,
        "https://publisher.example/a", null, ArticleAvailability.FullArticle, "Saved the full article.")]);

    private static IRenderedComponent<NewsTab> RenderWatched(BunitContext context, out FakeOwnerChanges changes)
    {
        changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        return context.Render<NewsTab>(parameters => parameters.Add(p => p.Title, "News").Add(p => p.Context,
            new PaneViewContext([], null, default, default, OwnerId: OwnerId)));
    }

    private static BunitContext CreateDigestContext(FakeGroupedDigest reader)
    {
        var context = CreateContext(new FakeSubscriptions([Daily], []));
        context.Services.AddSingleton<INewsGroupedDigestReader>(reader);
        return context;
    }

    private static PaneViewContext CompletedDigest() => PaneContext(new WorkItemProgress("digest", "news",
        "Refresh News digest", WorkItemStatus.Completed, 100, "Done.", Now, [], [], NewsJobKinds.DigestNews));

    private static FakeSubscriptions TwoFeedStore()
    {
        var other = Daily with { Id = Guid.NewGuid(), Title = "Other feed" };
        return new([Daily, other],
        [
            new(Daily.Id, "a", "Daily story", Daily.Title, null, null, null, null),
            new(other.Id, "b", "Other story", other.Title, null, null, null, null)
        ]);
    }

    [Fact]
    public async Task RefreshQueuesAnOwnerScopedJob()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), orchestrator);
        var tab = RenderSettings(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Refresh feeds").Click());

        // Assert
        Assert.Equal("refresh", tab.Find("[aria-labelledby=news-subscriptions-title] .pane-card__header button[data-action]").GetAttribute("data-action"));
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((NewsRefreshRequest.Source, NewsRefreshRequest.Title, NewsJobKinds.RefreshNews), (request.Source, request.Title, request.Kind));
        Assert.Contains("Feed refresh requested. See Queue for details.", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task AnActiveRefreshJobDisablesRefresh()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []));
        var tab = RenderSettings(context);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            new WorkItemProgress("refresh", NewsRefreshRequest.Source, NewsRefreshRequest.Title, WorkItemStatus.Running, 50,
                "Checking 1 feed.", Now, [], [], NewsJobKinds.RefreshNews))));

        // Assert
        Assert.True(Button(tab, "Refresh feeds").HasAttribute("disabled"));
        Assert.Equal("true", Button(tab, "Refresh feeds").GetAttribute("aria-busy"));
        Assert.Contains("Feed refresh running: Checking 1 feed.", tab.Markup);
    }

    [Fact]
    public async Task AnEmptyGroupedDigestOffersARefresh()
    {
        // Arrange
        await using var context = CreateDigestContext(new FakeGroupedDigest());
        var tab = Render(context);

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Contains("Refresh the digest", Text(tab));
        Assert.Equal("Refresh digest: grouped News", Button(tab, "Refresh digest").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task RefreshingTheGroupedDigestStartsARun()
    {
        // Arrange
        var digestRuns = new FakeDigestRuns();
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), digestRuns: digestRuns);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Refresh digest").Click());

        // Assert
        Assert.Equal(1, digestRuns.Starts);
        Assert.Contains("See Agents → Activity for details.", Text(tab));
    }

    [Fact]
    public async Task ARunningDigestJobDisablesRefreshAndReportsOnlyItsOwnProgress()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        var feedRefresh = new WorkItemProgress("refresh", NewsRefreshRequest.Source, NewsRefreshRequest.Title,
            WorkItemStatus.Running, 50, "Checking 1 feed.", Now, [], [], NewsJobKinds.RefreshNews);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(RunningDigest, feedRefresh)));

        // Assert
        Assert.True(Button(tab, "Refresh digest").HasAttribute("disabled"));
        // The digest reports its own refresh; feed refresh progress stays with stories and subscriptions.
        Assert.Contains("Digest refresh running: Generating digest.", Text(tab));
        Assert.DoesNotContain("Feed refresh", Text(tab));
        Assert.Contains("Refreshing sends eligible public article text and feed excerpts to hosted GitHub Copilot", Text(tab));
        Assert.Single(reader.Owners);
    }

    [Fact]
    public async Task GroupedDigestShowsRankReasonsCitationsAndReloadsAfterCompletion()
    {
        // Arrange
        var reader = new FakeGroupedDigest();
        await using var context = CreateDigestContext(reader);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(RunningDigest)));
        reader.Digest = new(Now.AddDays(-1), Now, "fixture", "v1",
        [
            new([new("Opens Friday.", ["a1"]), new("Opens Saturday.", ["a2"])],
                [new("a1", "https://one.example/a", "one.example", false, "hash", Now.AddHours(-1)),
                    new("a2", "https://two.example/b", "two.example", true, "hash", Now.AddHours(-2))],
                true, 2, Now.AddHours(-1))
        ], false);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(RunningDigest with
        {
            Status = WorkItemStatus.Completed, UpdatedAt = Now.AddSeconds(1)
        })));

        // Assert
        Assert.Equal([OwnerId, OwnerId], reader.Owners);
        var development = tab.Find(".developments li");
        Assert.Contains("2 publishers", development.TextContent);
        Assert.Contains("Latest coverage", development.TextContent);
        Assert.Contains("Conflicting reports", development.TextContent);
        Assert.Contains("feed excerpt only", development.TextContent);
        Assert.Equal(["https://one.example/a", "https://two.example/b"],
            development.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
    }

    private static readonly WorkItemProgress RunningDigest = new("digest", "news", "Refresh News digest", WorkItemStatus.Running, 0,
        "Generating digest.", Now, [], [], NewsJobKinds.DigestNews);

    [Fact]
    public async Task TheGroupedDigestListsDevelopmentsInTheirRankedOrder()
    {
        // Arrange
        await using var context = CreatePreferenceContext(new FakePreferences());
        var tab = Render(context);

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Equal(["Markets rally.", "Election results are in."], Statements(tab));
    }

    [Fact]
    public async Task BoostingATopicReRanksWhatMattersWithAReason()
    {
        // Arrange
        var preferences = new FakePreferences();
        await using var context = CreatePreferenceContext(preferences);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        tab.Find("#news-preference-value").Change("  Election ");

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-preferences-form").Submit());

        // Assert
        Assert.Equal((OwnerId, NewsPreferenceKind.Topic, "election", NewsPreferenceWeight.Boost), Assert.Single(preferences.Changes));
        Assert.Equal("", tab.Find("#news-preference-value").GetAttribute("value") ?? "");
        Assert.Equal(["Election results are in.", "Markets rally."], Statements(tab));
        Assert.StartsWith("Boosted topic “election” · 1 publisher", tab.Find(".developments li .rank-reason").TextContent);
    }

    [Fact]
    public async Task MutingASourceLeavesOutItsCoverage()
    {
        // Arrange
        await using var context = CreatePreferenceContext(new FakePreferences());
        var tab = await RenderBoostedElectionDigestAsync(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Mute two.example").Click());

        // Assert
        var markets = tab.FindAll(".developments li")[1];
        Assert.Contains("Muted source two.example: its coverage is left out.", markets.TextContent);
        Assert.Contains("1 publisher", markets.TextContent);
        Assert.Equal(["https://one.example/a"], markets.QuerySelectorAll("p > a").Select(link => link.GetAttribute("href")));
    }

    [Fact]
    public async Task MutingEverySourceOfADevelopmentHidesIt()
    {
        // Arrange
        await using var context = CreatePreferenceContext(new FakePreferences());
        var tab = await RenderBoostedElectionDigestAsync(context);
        await tab.InvokeAsync(() => Button(tab, "Mute two.example").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Mute one.example").Click());

        // Assert
        Assert.Equal(["Election results are in."], Statements(tab));
        Assert.Contains("1 development is hidden by your muted topics or sources.", Text(tab));
        Assert.Equal(["Boosted topic “election”", "Muted source one.example", "Muted source two.example"],
            tab.FindAll(".news-preference-list li > span").Select(item => item.TextContent));
    }

    [Fact]
    public async Task PreferencesBoostMuteAndResetReRankWhatMattersWithReasons()
    {
        // Arrange
        var preferences = new FakePreferences();
        await using var context = CreatePreferenceContext(preferences);
        var tab = await RenderBoostedElectionDigestAsync(context);
        await tab.InvokeAsync(() => Button(tab, "Mute two.example").Click());
        await tab.InvokeAsync(() => Button(tab, "Mute one.example").Click());
        await tab.InvokeAsync(() => Button(tab, "Reset all preferences").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm reset").Click());

        // Assert
        Assert.Equal([OwnerId], preferences.Resets);
        Assert.Equal(["Markets rally.", "Election results are in."], Statements(tab));
        Assert.Contains("No preferences yet.", Text(tab));
    }

    private static BunitContext CreatePreferenceContext(FakePreferences preferences)
    {
        var context = CreateContext(new FakeSubscriptions([Daily], []));
        context.Services.AddSingleton<INewsGroupedDigestReader>(new FakeGroupedDigest
        {
            Digest = new(Now.AddDays(-1), Now, "fixture", "v1",
            [
                new([new("Markets rally.", ["a1", "a2"])],
                    [new("a1", "https://one.example/a", "one.example", false, "hash", Now.AddHours(-1)),
                        new("a2", "https://two.example/b", "two.example", false, "hash", Now.AddHours(-2))],
                    false, 2, Now.AddHours(-1)),
                new([new("Election results are in.", ["b1"])],
                    [new("b1", "https://three.example/c", "three.example", false, "hash", Now.AddHours(-3))],
                    false, 1, Now.AddHours(-3)),
            ], false)
        });
        context.Services.AddSingleton<INewsPreferenceSettings>(preferences);
        return context;
    }

    private static async Task<IRenderedComponent<NewsTab>> RenderBoostedElectionDigestAsync(BunitContext context)
    {
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        tab.Find("#news-preference-value").Change("  Election ");
        await tab.InvokeAsync(() => tab.Find(".news-preferences-form").Submit());
        return tab;
    }

    [Fact]
    public async Task TheGroupedDigestShowsThatItIsLoading()
    {
        // Arrange
        await using var context = CreateDigestContext(new FakeGroupedDigest { Gate = new() });
        var tab = Render(context);

        // Act
        await Navigate(tab, "Grouped digest");

        // Assert
        Assert.Contains("Loading digest", Text(tab));
        Assert.DoesNotContain("Refresh the digest", Text(tab));
    }

    [Fact]
    public async Task APreferenceSavedDuringADigestReloadShowsImmediately()
    {
        // Arrange
        var preferences = new FakePreferences();
        await using var context = CreateDigestContext(new FakeGroupedDigest());
        context.Services.AddSingleton<INewsPreferenceSettings>(preferences);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        preferences.ListGate = new();
        tab.Render(parameters => parameters.Add(p => p.Context, CompletedDigest()));
        tab.Find("#news-preference-value").Change("transit");

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-preferences-form").Submit());

        // Assert
        Assert.Equal(["Boosted topic “transit”"], tab.FindAll(".news-preference-list li > span").Select(item => item.TextContent));
    }

    [Fact]
    public async Task DigestReloadThatReadPreferencesBeforeASaveKeepsTheSavedPreferences()
    {
        // Arrange
        var preferences = new FakePreferences();
        var reader = new FakeGroupedDigest { Gate = new() };
        await using var context = CreateDigestContext(reader);
        context.Services.AddSingleton<INewsPreferenceSettings>(preferences);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        await tab.InvokeAsync(() => reader.Gate.SetResult());
        tab.WaitForState(() => Text(tab).Contains("Refresh the digest"));
        var staleRead = preferences.ListGate = new();
        tab.Render(parameters => parameters.Add(p => p.Context, CompletedDigest()));
        tab.Find("#news-preference-value").Change("transit");
        await tab.InvokeAsync(() => tab.Find(".news-preferences-form").Submit());

        // Act
        await tab.InvokeAsync(() => staleRead.SetResult());

        // Assert
        tab.WaitForAssertion(() => Assert.DoesNotContain("Loading digest", Text(tab)));
        Assert.Equal(["Boosted topic “transit”"], tab.FindAll(".news-preference-list li > span").Select(item => item.TextContent));
    }

    [Fact]
    public async Task AnInvalidPublisherHostIsNotSaved()
    {
        // Arrange
        var preferences = new FakePreferences();
        await using var context = CreateDigestContext(new FakeGroupedDigest());
        context.Services.AddSingleton<INewsPreferenceSettings>(preferences);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        tab.Find("#news-preference-kind").Change(NewsPreferenceKind.Source.ToString());
        tab.Find("#news-preference-value").Change("example.com/path");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Mute").Click());

        // Assert
        Assert.Equal("Enter a publisher host such as example.com.", tab.Find("[role=alert]").TextContent);
        Assert.Empty(preferences.Changes);
    }

    [Fact]
    public async Task PreferenceValidationAndSaveFailuresShowAlerts()
    {
        // Arrange
        var preferences = new FakePreferences { SaveError = new UnavailableException() };
        await using var context = CreateDigestContext(new FakeGroupedDigest());
        context.Services.AddSingleton<INewsPreferenceSettings>(preferences);
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");
        tab.Find("#news-preference-kind").Change(NewsPreferenceKind.Source.ToString());
        tab.Find("#news-preference-value").Change("example.com");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Mute").Click());

        // Assert
        Assert.Equal("Couldn't save your News preferences. Try again.", tab.Find("[role=alert]").TextContent);
        Assert.Equal("example.com", tab.Find("#news-preference-value").GetAttribute("value"));
    }

    [Fact]
    public async Task GroupedDigestQueueFailureShowsRetryableError()
    {
        // Arrange
        var digestRuns = new FakeDigestRuns { QueueError = new UnavailableException() };
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), digestRuns: digestRuns);
        context.Services.AddSingleton<INewsGroupedDigestReader>(new FakeGroupedDigest());
        var tab = Render(context);
        await Navigate(tab, "Grouped digest");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Refresh digest").Click());

        // Assert
        Assert.Equal("Unable to queue the News digest. Try again.", tab.Find("[role=alert]").TextContent);
        Assert.False(Button(tab, "Refresh digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task FollowingAnOpmlListQueuesARefresh()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(store, orchestrator);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find("#news-opml-url").Change("https://lists.example/reading.opml"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-opml-form").Submit());

        // Assert
        Assert.Equal([(OwnerId, "https://lists.example/reading.opml")], store.Followed);
        Assert.Single(store.Lists);
        Assert.Equal(NewsJobKinds.RefreshNews, Assert.Single(orchestrator.Requests).Request.Kind);
        Assert.Contains("List followed from lists.example/reading.opml", tab.Find("[data-state=news-source-saved]").TextContent);
        Assert.False(Button(tab, "Refresh feeds").HasAttribute("disabled"));
        Assert.Contains("Reading list", tab.Find(".news-opml-list").TextContent);
        Assert.Equal("", tab.Find("#news-opml-url").GetAttribute("value") ?? "");
        Assert.All(store.Owners, owner => Assert.Equal(OwnerId, owner));
    }

    [Fact]
    public async Task FollowingAnAlreadyFollowedListSaysSo()
    {
        // Arrange
        var store = FollowedListStore();
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => Button(tab, "Unfollow list").Click());
        await tab.InvokeAsync(() => Button(tab, "Cancel unfollow").Click());
        await tab.InvokeAsync(() => tab.Find("#news-opml-url").Change("https://lists.example/reading.opml"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-opml-form").Submit());

        // Assert
        Assert.Contains("You already follow this list.", tab.Find("[role=status]").TextContent);
        Assert.Single(store.Lists);
    }

    [Fact]
    public async Task ListFeedsPointBackToTheirList()
    {
        // Arrange
        await using var context = CreateContext(FollowedListStore());
        var tab = RenderSettings(context);

        // Act
        await SelectFeed(tab, "Listed feed");

        // Assert
        Assert.Contains("From list: Reading list", Text(tab));
        Assert.Contains("remove it from that list or unfollow the list", Text(tab));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() == "Remove feed");
    }

    [Fact]
    public async Task UnfollowingAListRemovesItsFeeds()
    {
        // Arrange
        var store = FollowedListStore();
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => Button(tab, "Unfollow list").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm unfollow").Click());

        // Assert
        Assert.Empty(store.Lists);
        Assert.Contains("List unfollowed", tab.Find("[role=status]").TextContent);
        Assert.DoesNotContain("Listed feed", Text(tab));
    }

    private static FakeSubscriptions FollowedListStore()
    {
        var store = new FakeSubscriptions([], []);
        var list = new NewsOpmlListView(Guid.NewGuid(), "https://lists.example/reading.opml", "Reading list", null, null);
        store.Lists.Add(list);
        store.Feeds.Add(Daily with { Id = Guid.NewGuid(), Title = "Listed feed", OpmlListId = list.Id });
        return store;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshIsDisabledWithoutAnActiveFeed(bool hasPausedFeed)
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions(hasPausedFeed ? [Paused] : [], []));

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.True(Button(tab, "Refresh feeds").HasAttribute("disabled"));
    }

    [Fact]
    public async Task SettingsWithoutFeedsSayNoneAreFollowed()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([], []));

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.Contains("You don't follow any feeds yet.", tab.Markup);
        Assert.Empty(tab.FindAll(".feed-row, .story-row"));
        Assert.Empty(tab.FindAll("[data-state=news-source-saved]"));
    }

    [Fact]
    public async Task AddingAFeedSavesItAndReloadsTheList()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find(".news-add-form input[type=url]").Change("https://feeds.example/new.xml"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-add-form").Submit());

        // Assert
        Assert.Equal((OwnerId, "https://feeds.example/new.xml"), Assert.Single(store.Added));
        Assert.Equal([OwnerId, OwnerId], store.Listed);
        Assert.Contains("Feed saved from feeds.example/new.xml", tab.Find("[role=status]").TextContent);
        Assert.Contains("New feed", tab.Markup);
    }

    [Fact]
    public async Task AddingAFollowedFeedReportsTheDuplicateWithoutConfirmingIt()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([], []));
        var tab = RenderSettings(context);
        await AddFeedAsync(tab, "https://feeds.example/new.xml");
        await tab.InvokeAsync(() => tab.Find(".news-add-form input[type=url]").Change("https://feeds.example/new.xml"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-add-form").Submit());

        // Assert
        Assert.Equal("You already follow this feed.", tab.Find("[role=status]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=news-source-saved]"));
    }

    [Theory]
    [InlineData("http://127.0.0.1/feed.xml", "Destination blocked.", false)]
    [InlineData("https://feeds.example/unavailable.xml", "Enter a publicly available feed URL.", true)]
    public async Task RejectedFeedInputDoesNotSaveASubscription(string url, string error, bool hasTwoFeeds)
    {
        // Arrange
        var store = new FakeSubscriptions(hasTwoFeeds ? [Daily] : [], []);
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await AddFeedAsync(tab, "https://feeds.example/new.xml");
        store.AddFailure = new FeedInputException(error);
        await tab.InvokeAsync(() => tab.Find(".news-add-form input[type=url]").Change(url));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-add-form").Submit());

        // Assert
        Assert.Equal(error, tab.Find("[role=alert]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=news-source-saved]"));
        Assert.Equal(hasTwoFeeds ? 2 : 1, store.Feeds.Count);
    }

    private static async Task AddFeedAsync(IRenderedComponent<NewsSourcesSettingsTab> tab, string url)
    {
        await tab.Find(".news-add-form input[type=url]").ChangeAsync(url);
        await tab.Find(".news-add-form").SubmitAsync();
    }

    [Fact]
    public async Task SettingsOnlyConfirmsNewSubscriptionsAndLinksToTheReader()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSubscriptions([], []), orchestrator);
        var tab = RenderSettings(context);
        await tab.Find(".news-add-form input[type=url]").ChangeAsync("https://feeds.example/daily.xml?token=fixture");

        // Act
        await tab.Find(".news-add-form").SubmitAsync();

        // Assert
        var result = tab.Find("[data-state=news-source-saved]");
        Assert.Contains("feeds.example/daily.xml", result.TextContent);
        Assert.Contains("when feeds refresh", result.TextContent);
        Assert.DoesNotContain("token", result.TextContent);
        Assert.Equal("Read News", result.QuerySelector("a[href='./news']")?.TextContent.Trim());
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task AddingAnotherFeedConfirmsItInstead()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await AddFeedAsync(tab, "https://feeds.example/daily.xml");
        await tab.Find(".news-add-form input[type=url]").ChangeAsync("https://feeds.example/additional.xml");

        // Act
        await tab.Find(".news-add-form").SubmitAsync();

        // Assert
        Assert.Contains("additional.xml", tab.Find("[data-state=news-source-saved]").TextContent);
        Assert.Equal(2, store.Feeds.Count);
    }

    [Fact]
    public async Task SelectingAFeedInSettingsOpensItsDetailWithABackAction()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []));
        var tab = RenderSettings(context);

        // Act
        await SelectFeed(tab, "Daily feed");

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal("Back to subscriptions", tab.Shell().BackLabel);
        Assert.Equal("Daily feed", tab.DetailHeading().TextContent);
        Assert.Equal("true", tab.Find(".feed-row").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task UploadingAnOpmlFileShowsAPreviewWithoutSaving()
    {
        // Arrange
        var store = OpmlPreviewStore();
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);

        // Act
        tab.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("<opml/>", "reading.opml"));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));
        Assert.Contains("1 new, 1 duplicate, 1 rejected. Nothing has been saved.", Text(tab));
        Assert.Contains("Entry 3: Rejected — Destination blocked.", Text(tab));
        Assert.Equal([OwnerId], store.Previewed);
        Assert.Empty(store.Confirmed);
    }

    [Fact]
    public async Task CancellingAnOpmlImportSavesNothing()
    {
        // Arrange
        var store = OpmlPreviewStore();
        await using var context = CreateContext(store);
        var tab = RenderOpmlPreview(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Cancel import").Click());

        // Assert
        Assert.DoesNotContain("OPML preview", tab.Markup);
        Assert.Equal("Import canceled. No feeds were saved.", tab.Find("[role=status]").TextContent);
        Assert.Empty(store.Confirmed);
        Assert.Empty(tab.FindAll("[data-state=news-source-saved]"));
    }

    [Fact]
    public async Task OpmlPreviewSavesNothingUntilConfirmed()
    {
        // Arrange
        var store = OpmlPreviewStore();
        await using var context = CreateContext(store);
        var tab = RenderOpmlPreview(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm import").Click());

        // Assert
        Assert.Equal((OwnerId, store.Preview), Assert.Single(store.Confirmed));
        Assert.Contains("Imported 1 feed.", tab.Find("[role=status]").TextContent);
        Assert.Contains("Daily feed", tab.Markup);
    }

    private static FakeSubscriptions OpmlPreviewStore() => new([], [])
    {
        Preview = new NewsImportPreview(OwnerId,
        [
            new(1, "https://feeds.example/daily.xml", "Reading", ImportDisposition.New, "Valid feed, ready to import.",
                new ValidatedFeed("https://feeds.example/daily.xml", new FeedMetadata("Daily feed", null))),
            new(2, "https://feeds.example/daily.xml", "Reading", ImportDisposition.Duplicate, "Already listed in entry 1."),
            new(3, null, null, ImportDisposition.Rejected, "Destination blocked.")
        ])
    };

    private static IRenderedComponent<NewsSourcesSettingsTab> RenderOpmlPreview(BunitContext context)
    {
        var tab = RenderSettings(context);
        tab.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("<opml/>", "reading.opml"));
        tab.WaitForState(() => tab.Markup.Contains("OPML preview"));
        return tab;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ChooserImportUsesTheActuallySavedFeedsToChooseItsDestination(int savedCount)
    {
        // Arrange
        var rows = Enumerable.Range(1, 2).Select(index =>
        {
            var url = $"https://feeds.example/{index}.xml";
            return new ImportRow(index, url, null, ImportDisposition.New, "Ready",
                new ValidatedFeed(url, new FeedMetadata($"Feed {index}", null)));
        }).ToArray();
        var store = new FakeSubscriptions([], []) { Preview = new(OwnerId, rows) };
        foreach (var row in rows.Take(rows.Length - savedCount))
            store.Feeds.Add(Daily with { Id = Guid.NewGuid(), FeedUrl = row.Feed!.Url });

        await using var context = CreateContext(store);
        ConnectionAddResult? result = null;
        var tab = context.Render<NewsSourcesSettingsTab>(parameters => parameters.Add(p => p.Title, "News sources")
            .Add(p => p.ConnectionDetailSelection, new(ConnectionDetailKind.Add))
            .Add(p => p.Context, PaneContext() with
            {
                ConnectionAdded = EventCallback.Factory.Create<ConnectionAddResult>(this, saved => result = saved),
            }));
        tab.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("<opml/>", "reading.opml"));
        tab.WaitForState(() => tab.Markup.Contains("OPML preview"));

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm import").Click());

        // Assert
        if (savedCount == 0)
            Assert.Null(result);
        else if (savedCount == 1)
            Assert.Equal(new ConnectionAddResult(ConnectionRoutes.Item("news", store.Feeds[^1].Id.ToString("D")),
                "Imported 1 feed; skipped 1 already followed. Stories are added when feeds refresh."), result);
        else
            Assert.Equal(new ConnectionAddResult(ConnectionRoutes.List, "Imported 2 feeds. Stories are added when feeds refresh."), result);
    }

    [Fact]
    public async Task EditSendsTheOpenedVersionAndReportsConflicts()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []) { EditResult = NewsEditResult.Conflict };
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await SelectFeed(tab, "Daily feed");
        await tab.InvokeAsync(() => Button(tab, "Edit subscription").Click());
        await tab.InvokeAsync(() => tab.Find(".news-edit-form input[maxlength='256'][required]").Change("Renamed"));
        await tab.InvokeAsync(() => tab.Find(".news-edit-form input[type=checkbox]").Change(true));

        // Act
        await tab.InvokeAsync(() => Button(tab, "Save changes").Click());

        // Assert
        Assert.Equal((OwnerId, Daily.Id, Daily.Version, "Renamed", "Reading", true), Assert.Single(store.Edits));
        Assert.Equal(PaneRegion.CommandInfo, tab.RegionOf("news-notices"));
        Assert.Contains("This feed changed in another tab", tab.Find("[role=status]").TextContent);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent == "Save changes");
    }

    [Fact]
    public async Task RemovingAFeedAsksForConfirmation()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []));
        var tab = RenderSettings(context);
        await SelectFeed(tab, "Daily feed");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Remove feed").Click());

        // Assert
        Assert.Contains("Remove this feed from future digests?", tab.Markup);
    }

    [Fact]
    public async Task CancellingRemovalKeepsTheFeed()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await SelectFeed(tab, "Daily feed");
        await tab.InvokeAsync(() => Button(tab, "Remove feed").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Cancel removal").Click());

        // Assert
        Assert.Empty(store.Removed);
    }

    [Fact]
    public async Task RemovalNeedsConfirmation()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store);
        var tab = RenderSettings(context);
        await SelectFeed(tab, "Daily feed");
        await tab.InvokeAsync(() => Button(tab, "Remove feed").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm removal").Click());

        // Assert
        Assert.Equal((OwnerId, Daily.Id), Assert.Single(store.Removed));
        Assert.Equal("Feed removed.", tab.Find("[role=status]").TextContent);
        Assert.Contains("You don't follow any feeds yet.", tab.Markup);
        Assert.Contains("Select a subscription to edit it or manage its access.", tab.Markup);
    }

    [Fact]
    public async Task TheRailSummaryNamesTheCurrentView()
    {
        // Arrange
        await using var context = CreateContext(LongHeadlineStore());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("All stories", tab.Shell().RailSummary);
        Assert.Equal(LongHeadline, tab.Find(".story-row__title").TextContent);
    }

    [Fact]
    public async Task SelectingAStoryOpensItsDetailWithABackAction()
    {
        // Arrange
        await using var context = CreateContext(LongHeadlineStore());
        var tab = Render(context);

        // Act
        await SelectStory(tab, "A synthetic headline");

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal("Back to stories", tab.Shell().BackLabel);
        Assert.Equal(LongHeadline, tab.DetailHeading().TextContent);
        Assert.Equal("true", tab.Find(".story-row").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task ChoosingAFeedRenamesTheRailSummaryAndClosesTheDetail()
    {
        // Arrange
        await using var context = CreateContext(LongHeadlineStore());
        var tab = Render(context);
        await SelectStory(tab, "A synthetic headline");

        // Act
        await Navigate(tab, "Daily feed");

        // Assert
        Assert.Equal("Daily feed", tab.Shell().RailSummary);
        Assert.Equal(0, tab.Shell().DetailRequest);
    }

    [Fact]
    public async Task StoriesShowThatTheyAreLoading()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []) { ListGate = new() });

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(PaneRegion.Main, tab.RegionOf("loading-stories"));
        Assert.Equal("Loading stories…", tab.Find(".pane-state--loading").TextContent.Trim());
    }

    [Fact]
    public async Task NoStoriesShowAnEmptyStateThatLeadsToSettings()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []) { ListGate = new() };
        await using var context = CreateContext(store);
        var tab = Render(context);

        // Act
        await tab.InvokeAsync(() => store.ListGate.SetResult());

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("No saved news entries yet.", tab.Find(".pane-state--empty").TextContent));
        Assert.Equal(PaneRegion.Main, tab.RegionOf("no-stories"));
        Assert.Empty(tab.FindAll("article[aria-label] > header > h3"));
        Assert.Equal("Manage news sources", tab.Find("a[href='./connections/news']").TextContent.Trim());
    }

    [Fact]
    public async Task UnavailableSavedDataOffersARetry()
    {
        // Arrange
        await using var context = CreateContext(UnavailableStore());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Unable to access saved news. Try again.", tab.Find(".news-notice[role=alert]").TextContent);
        Assert.Equal(PaneRegion.Main, tab.RegionOf("load-failed"));
        Assert.Contains("Stories couldn't be loaded.", tab.Find(".pane-state--error").TextContent);
    }

    [Fact]
    public async Task RetryingUnavailableSavedDataShowsTheStories()
    {
        // Arrange
        var store = UnavailableStore();
        await using var context = CreateContext(store);
        var tab = Render(context);
        store.ListFailure = null;

        // Act
        await tab.InvokeAsync(() => Button(tab, "Retry loading stories").Click());

        // Assert
        Assert.Empty(tab.FindAll("[role=alert]"));
        Assert.Contains("Saved story", tab.Markup);
    }

    [Fact]
    public async Task SignedOutUsersSeeNoStories()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store, owner: false);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Sign in to read News.", tab.Find("[role=alert]").TextContent);
        Assert.Empty(store.Owners);
        Assert.Empty(tab.FindAll("button"));
        Assert.Empty(tab.RegionControlIds(PaneRegion.Rail));
        Assert.Empty(tab.FindAll("nav[aria-label='News navigation']"));
    }

    [Fact]
    public async Task SignedOutUsersSeeNoSubscriptions()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), owner: false);

        // Act
        var sources = RenderSettings(context);

        // Assert
        Assert.Equal("Sign in to manage subscriptions.", sources.Find("[role=alert]").TextContent);
        Assert.Empty(sources.FindAll("button"));
    }

    private const string LongHeadline = "A synthetic headline about riverside transit, library hours, park budgets and "
        + "pneumonoultramicroscopicsilicovolcanoconiosis that keeps going well past the edge of a phone";

    private static FakeSubscriptions LongHeadlineStore() => new([Daily, Paused],
        [new(Daily.Id, "a", LongHeadline, Daily.Title, "https://publisher.example/a", "Short excerpt", null, null)]);

    private static FakeSubscriptions UnavailableStore() => new([Daily],
        [new(Daily.Id, "a", "Saved story", Daily.Title, null, null, null, null)]) { ListFailure = new UnavailableException() };

    [Fact]
    public async Task StoriesUseFeedExcerptsForAISummariesWithoutOptIn()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]));
        var tab = Render(context);

        // Act
        await SelectStory(tab, "Protected story");

        // Assert
        Assert.Contains("Feed excerpt only for AI summaries.", Text(tab));
    }

    [Fact]
    public async Task TypedCredentialSecretsAreNotRendered()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]), credentials: new FakeCredentials());
        var sources = await OpenArticleCredentialFormAsync(context);

        // Act
        await sources.InvokeAsync(() => sources.Find(".news-credential-form input[type=password]").Change(ProtectedToken));

        // Assert
        Assert.DoesNotContain(ProtectedToken, sources.Markup);
    }

    [Fact]
    public async Task CredentialInputIsNotRenderedAndRemoteArticleTextRequiresOptIn()
    {
        // Arrange
        var settings = new FakeCredentials();
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]), credentials: settings);
        var sources = await OpenArticleCredentialFormAsync(context);
        await sources.InvokeAsync(() => sources.Find(".news-credential-form input[type=password]").Change(ProtectedToken));

        // Act
        await sources.InvokeAsync(() => sources.Find(".news-credential-form").Submit());

        // Assert
        Assert.DoesNotContain(ProtectedToken, sources.Markup);
        Assert.Contains("GitHub Copilot's remote model", Text(sources));
        Assert.False(Assert.Single(settings.Access).AllowRemoteArticleText);
    }

    [Fact]
    public async Task AllowingFullArticleTextSavesTheOptIn()
    {
        // Arrange
        var settings = ConnectedArticleCredentials(allowRemoteArticleText: false);
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]), credentials: settings);
        var sources = RenderSettings(context);
        await SelectFeed(sources, "Daily feed");

        // Act
        await sources.InvokeAsync(() => Button(sources, "Allow full article text for AI summaries").Click());

        // Assert
        Assert.True(Assert.Single(settings.Access).AllowRemoteArticleText);
    }

    [Fact]
    public async Task OptingInStopsStoriesUsingOnlyTheFeedExcerpt()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]),
            credentials: ConnectedArticleCredentials(allowRemoteArticleText: false));
        var tab = RenderWatched(context, out var changes);
        await SelectStory(tab, "Protected story");
        var sources = RenderSettings(context);
        await SelectFeed(sources, "Daily feed");
        await sources.InvokeAsync(() => Button(sources, "Allow full article text for AI summaries").Click());

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.FeedSources));

        // Assert
        Assert.DoesNotContain("Feed excerpt only for AI summaries.", Text(tab));
    }

    [Fact]
    public async Task ReturningToExcerptsOnlyShowsTheFeedExcerptAgain()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ProtectedStory]),
            credentials: ConnectedArticleCredentials(allowRemoteArticleText: true));
        var tab = RenderWatched(context, out var changes);
        await SelectStory(tab, "Protected story");
        var sources = RenderSettings(context);
        await SelectFeed(sources, "Daily feed");
        await sources.InvokeAsync(() => Button(sources, "Use excerpts only").Click());

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.FeedSources));

        // Assert
        Assert.Contains("Feed excerpt only for AI summaries.", Text(tab));
    }

    private const string ProtectedToken = "synthetic-fixture-token";

    private static readonly NewsDigestEntry ProtectedStory = new(Daily.Id, "a", "Protected story", Daily.Title,
        "https://publisher.example/story", "Public excerpt", ArticleAvailability.FullArticle, "Retrieved.", "https://publisher.example");

    private static FakeCredentials ConnectedArticleCredentials(bool allowRemoteArticleText)
    {
        var credentials = new FakeCredentials();
        credentials.Access.Add(new(Daily.Id, NewsCredentialUse.Article, "https://publisher.example", NewsCredentialStatus.Connected,
            allowRemoteArticleText));
        return credentials;
    }

    private static async Task<IRenderedComponent<NewsSourcesSettingsTab>> OpenArticleCredentialFormAsync(BunitContext context)
    {
        var sources = RenderSettings(context);
        await SelectFeed(sources, "Daily feed");
        await sources.InvokeAsync(() => Button(sources, "Add article credentials").Click());
        await sources.InvokeAsync(() => sources.Find(".news-credential-form input[type=url]").Change("https://publisher.example"));
        await sources.InvokeAsync(() => sources.Find(".news-credential-form select").Change("Bearer"));
        return sources;
    }

    [Fact]
    public async Task SettingsExplainThatPublisherArticlesUseFeedExcerptsWithNoSignIn()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [PublisherStory()]));

        // Act
        var sources = RenderSettings(context);

        // Assert
        Assert.Contains("Supported publishers", Text(sources));
        Assert.Contains("the digest uses feed excerpts for their articles.", Text(sources));
        Assert.Contains("About the API", sources.Markup);
        Assert.DoesNotContain(sources.FindAll("button"), button => button.TextContent.Contains("Sign in", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PublisherArticlesShowTheFeedExcerptWithoutStoryActions()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [PublisherStory()]));
        var tab = Render(context);

        // Act
        await SelectStory(tab, "Publisher story");

        // Assert
        Assert.Contains("Feed excerpt only", Text(tab));
        Assert.Empty(tab.FindAll(StoryActions + " button"));
    }

    [Fact]
    public async Task StoriesWithExpiredArticleCredentialsShowTheFeedExcerpt()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ExpiredTokenStory()]), credentials: ExpiredCredentials());
        var tab = Render(context);

        // Act
        await SelectStory(tab, "Expired token story");

        // Assert
        Assert.Contains($"Feed excerpt only: {ExpiredReason}", Text(tab));
        Assert.DoesNotContain("Sign-in required", Text(tab));
        Assert.Empty(tab.FindAll(StoryActions + " button"));
    }

    [Fact]
    public async Task AFeedWithExpiredArticleCredentialsOffersReconnect()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], [ExpiredTokenStory()]), credentials: ExpiredCredentials());
        var sources = RenderSettings(context);

        // Act
        await SelectFeed(sources, "Daily feed");

        // Assert
        // Reconnecting stays with the feed's saved credentials.
        Assert.Contains(sources.FindAll("button"), button => button.TextContent.Trim() == "Reconnect article access");
    }

    private const string ExpiredReason = "The saved credentials for this source stopped working, so News shows the feed excerpt.";

    private static NewsDigestEntry PublisherStory() => new(Daily.Id, "a", "Publisher story", Daily.Title, "https://publisher.example/story",
        "Public excerpt", ArticleAvailability.FeedExcerptOnly, "The publisher requires sign-in or a subscription.");

    private static NewsDigestEntry ExpiredTokenStory() => new(Daily.Id, "a", "Expired token story", Daily.Title,
        "https://publisher.example/a", "Excerpt", ArticleAvailability.FeedExcerptOnly, ExpiredReason, "https://publisher.example");

    private static FakeCredentials ExpiredCredentials()
    {
        var credentials = new FakeCredentials();
        credentials.Access.Add(new(Daily.Id, NewsCredentialUse.Article, "https://publisher.example", NewsCredentialStatus.SignInRequired, false));
        return credentials;
    }

    [Fact]
    public async Task WithoutPublishersTheSupportedListSaysSo()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: new FakePublishers(includeConfigured: false));

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.Contains("No publishers are on your supported list yet.", Text(tab));
    }

    [Fact]
    public async Task APublisherWithAnInvalidOriginIsRejected()
    {
        // Arrange
        var publishers = new FakePublishers(includeConfigured: false);
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: publishers);
        var tab = RenderSettings(context);
        FillPublisherForm(tab, "http://custom.example");

        // Act
        await tab.InvokeAsync(() => tab.Find("form[aria-label='Add a publisher']").Submit());

        // Assert
        Assert.Contains("This publisher has an invalid origin.", Text(tab));
        Assert.Equal(["https://id.custom.example", "https://sso.custom.example"], publishers.Inputs.Single().NavigationOrigins);
        Assert.Empty(publishers.Calls);
    }

    [Fact]
    public async Task OwnerCanAddEditAndRemoveTheirOwnPublishersButNotConfiguredOnes()
    {
        // Arrange
        var publishers = new FakePublishers(includeConfigured: false);
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: publishers);
        var tab = RenderSettings(context);
        FillPublisherForm(tab, "https://custom.example");

        // Act
        await tab.InvokeAsync(() => tab.Find("form[aria-label='Add a publisher']").Submit());

        // Assert
        Assert.Contains("Added Custom News to your supported publishers.", tab.Find("[role=status]").TextContent);
        Assert.Equal("", tab.Find("form[aria-label='Add a publisher'] input").GetAttribute("value") ?? "");
        Assert.Contains("Added by you", Text(tab));
        Assert.Equal([(OwnerId, "add", "Custom News")], publishers.Calls);
    }

    [Fact]
    public async Task EditingAPublisherStartsFromItsSavedValues()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: CustomPublishers());
        var tab = RenderSettings(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Edit Custom News").Click());

        // Assert
        var edit = tab.Find("form[aria-label='Edit Custom News']");
        Assert.Equal("https://custom.example/login", edit.QuerySelectorAll("input")[2].GetAttribute("value"));
    }

    [Fact]
    public async Task EditingAPublisherSavesIt()
    {
        // Arrange
        var publishers = CustomPublishers();
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: publishers);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => Button(tab, "Edit Custom News").Click());
        tab.Find("form[aria-label='Edit Custom News']").QuerySelectorAll("input")[0].Change("Renamed News");

        // Act
        await tab.InvokeAsync(() => tab.Find("form[aria-label='Edit Custom News']").Submit());

        // Assert
        Assert.Contains("Saved Renamed News.", tab.Find("[role=status]").TextContent);
        Assert.Equal([(OwnerId, "update", "custom-1")], publishers.Calls);
    }

    [Fact]
    public async Task RemovingAPublisherAsksForConfirmation()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: CustomPublishers());
        var tab = RenderSettings(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Remove Custom News").Click());

        // Assert
        Assert.Contains("Remove Custom News from your supported publishers?", Text(tab));
    }

    [Fact]
    public async Task ConfirmingPublisherRemovalRemovesIt()
    {
        // Arrange
        var publishers = CustomPublishers();
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: publishers);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => Button(tab, "Remove Custom News").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Confirm removal").Click());

        // Assert
        Assert.Equal([(OwnerId, "remove", "custom-1")], publishers.Calls);
        Assert.Contains("Removed Custom News.", tab.Find("[role=status]").TextContent);
    }

    private static void FillPublisherForm(IRenderedComponent<NewsSourcesSettingsTab> tab, string origin)
    {
        var form = tab.Find("form[aria-label='Add a publisher']");
        form.QuerySelectorAll("input")[0].Change("Custom News");
        form.QuerySelectorAll("input")[1].Change(origin);
        form.QuerySelectorAll("input")[2].Change("https://custom.example/login");
        form.QuerySelector("textarea")!.Change("https://id.custom.example\n\n https://sso.custom.example ");
    }

    private static FakePublishers CustomPublishers()
    {
        var publishers = new FakePublishers(includeConfigured: false);
        publishers.Added.Add(new("custom-1", "Custom News", "https://custom.example", null)
        {
            IsCustom = true, SignInUrl = "https://custom.example/login"
        });
        return publishers;
    }

    [Fact]
    public async Task ConfiguredPublishersOfferNoEditOrRemove()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []));

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.Contains("Configured", Text(tab));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim().StartsWith("Edit ", StringComparison.Ordinal)
            || button.TextContent.Trim().StartsWith("Remove ", StringComparison.Ordinal));
    }

    private static readonly NewsPublisherView Fixture =
        new("fixture-news", "Fixture News", "https://publisher.example", null);

    private sealed class FakeGroupedDigest : INewsGroupedDigestReader
    {
        // The real source is scoped to the signed-in user.
        private readonly Guid owner = OwnerId;

        public NewsGroupedDigest? Digest { get; set; }
        public List<Guid> Owners { get; } = [];
        public TaskCompletionSource? Gate { get; set; }

        public async Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct)
        {
            Owners.Add(owner);
            if (Gate is { } gate)
            {
                await gate.Task;
            }
            return Digest;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesOtherThanTheOwnersNewsDoNotReload(bool newsForAnotherOwner)
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store);
        var tab = RenderWatched(context, out var changes);

        // Act
        await tab.InvokeAsync(() => changes.Publish(newsForAnotherOwner ? Guid.NewGuid() : OwnerId,
            newsForAnotherOwner ? ChangeTopic.News : ChangeTopic.Jobs));

        // Assert
        Assert.Single(store.Listed);
    }

    [Fact]
    public async Task ReloadsWhenTheOwnersNewsChanges()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store);
        var tab = RenderWatched(context, out var changes);

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));

        // Assert
        Assert.Equal([OwnerId, OwnerId], store.Listed);
    }

    [Fact]
    public async Task SourceHelpersAreHiddenWhenNoneAreRegistered()
    {
        // Arrange
        await using var context = CreateContext(new FakeSubscriptions([Daily], []));
        context.Services.AddSingleton<INewsSourceHelpers>(new FakeSourceHelpers([]));

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.Empty(tab.FindAll(".news-helpers"));
        Assert.NotNull(tab.Find(".news-add-form"));
    }

    [Fact]
    public async Task SourceHelpersListTheirChoicesWithTheFirstInputLabel()
    {
        // Arrange
        await using var context = CreateHelperContext(new FakeSubscriptions([], []), CandidateHelpers());

        // Act
        var tab = RenderSettings(context);

        // Assert
        Assert.Equal(["First site", "Second site"], tab.FindAll("#news-helper option").Select(option => option.TextContent));
        Assert.Equal("Name", tab.Find("label[for=news-helper-input]").TextContent);
    }

    [Fact]
    public async Task ChoosingASourceHelperShowsItsPlaceholder()
    {
        // Arrange
        await using var context = CreateHelperContext(new FakeSubscriptions([], []), CandidateHelpers());
        var tab = RenderSettings(context);

        // Act
        await tab.InvokeAsync(() => tab.Find("#news-helper").Change("second"));

        // Assert
        Assert.Equal("https://second.example/", tab.Find("#news-helper-input").GetAttribute("placeholder"));
    }

    [Fact]
    public async Task ResolvingASourceHelperListsItsCandidates()
    {
        // Arrange
        var helpers = CandidateHelpers();
        await using var context = CreateHelperContext(new FakeSubscriptions([], []), helpers);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find("#news-helper").Change("second"));
        await tab.InvokeAsync(() => tab.Find("#news-helper-input").Change("second.example"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-helpers-form").Submit());

        // Assert
        Assert.Equal(("second", "second.example"), Assert.Single(helpers.Resolved));
        var rows = tab.FindAll(".news-helpers-candidate");
        Assert.Equal(3, rows.Count);
        Assert.Contains("Can't be followed: Destination blocked", rows[2].TextContent);
        Assert.Empty(rows[2].QuerySelectorAll("button"));
    }

    [Fact]
    public async Task PreviewingASourceHelperCandidateFollowsNothing()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        var helpers = CandidateHelpers();
        await using var context = CreateHelperContext(store, helpers);
        var tab = await RenderResolvedCandidatesAsync(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Preview Commits").Click());

        // Assert
        Assert.Equal(["https://second.example/commits.atom"], helpers.Previewed);
        Assert.Contains("Commits feed", tab.Find("[aria-label='Feed preview']").TextContent);
        Assert.Empty(store.Added);
    }

    [Fact]
    public async Task CancellingASourceHelperPreviewFollowsNothing()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        await using var context = CreateHelperContext(store, CandidateHelpers());
        var tab = await RenderResolvedCandidatesAsync(context);
        await tab.InvokeAsync(() => Button(tab, "Preview Commits").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Cancel preview").Click());

        // Assert
        Assert.Empty(tab.FindAll("[aria-label='Feed preview']"));
        Assert.Contains("No feed was followed.", Text(tab));
        Assert.Empty(store.Added);
    }

    [Fact]
    public async Task SourceHelperCandidateIsFollowedOnlyAfterItsPreviewIsConfirmed()
    {
        // Arrange
        var store = new FakeSubscriptions([], []);
        await using var context = CreateHelperContext(store, CandidateHelpers());
        var tab = await RenderResolvedCandidatesAsync(context);
        await tab.InvokeAsync(() => Button(tab, "Preview Commits").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Follow feed").Click());

        // Assert
        Assert.Equal((OwnerId, "https://second.example/commits.atom"), Assert.Single(store.Added));
        Assert.Empty(tab.FindAll(".news-helpers-candidate, [aria-label='Feed preview']"));
    }

    private static FakeSourceHelpers CandidateHelpers() => new([new("first", "First site", "Name", "e.g. dotnet"),
        new("second", "Second site", "Address", "https://second.example/")])
    {
        Candidates =
        [
            new("Releases", "https://second.example/releases.atom"),
            new("Commits", "https://second.example/commits.atom"),
            new("Internal", null, "Destination blocked: the address is not public."),
        ],
    };

    private static BunitContext CreateHelperContext(FakeSubscriptions store, FakeSourceHelpers helpers)
    {
        var context = CreateContext(store);
        context.Services.AddSingleton<INewsSourceHelpers>(helpers);
        return context;
    }

    private static async Task<IRenderedComponent<NewsSourcesSettingsTab>> RenderResolvedCandidatesAsync(BunitContext context)
    {
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find("#news-helper").Change("second"));
        await tab.InvokeAsync(() => tab.Find("#news-helper-input").Change("second.example"));
        await tab.InvokeAsync(() => tab.Find(".news-helpers-form").Submit());
        return tab;
    }

    [Fact]
    public async Task SourceHelperFailuresAreShownAndAlreadyFollowedPreviewsCantBeFollowed()
    {
        // Arrange
        var helpers = new FakeSourceHelpers([new("site", "Site", "Name", null)])
        {
            Failure = new FeedInputException("No feed was found with Site. Check what you entered, or follow the feed by its URL."),
        };
        await using var context = CreateHelperContext(new FakeSubscriptions([Daily], []), helpers);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find("#news-helper-input").Change("missing"));

        // Act
        await tab.InvokeAsync(() => tab.Find(".news-helpers-form").Submit());

        // Assert
        Assert.Contains("No feed was found with Site.", tab.Find("[role=alert]").TextContent);
        Assert.Empty(tab.FindAll(".news-helpers-candidate"));
    }

    [Fact]
    public async Task AnAlreadyFollowedSourceHelperPreviewCantBeFollowed()
    {
        // Arrange
        var store = new FakeSubscriptions([Daily], []);
        var helpers = new FakeSourceHelpers([new("site", "Site", "Name", null)])
        {
            Candidates = [new("Daily", Daily.FeedUrl)],
            AlreadyFollowed = true,
        };
        await using var context = CreateHelperContext(store, helpers);
        var tab = RenderSettings(context);
        await tab.InvokeAsync(() => tab.Find("#news-helper-input").Change("daily"));
        await tab.InvokeAsync(() => tab.Find(".news-helpers-form").Submit());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Preview Daily").Click());

        // Assert
        Assert.Contains("You already follow this feed.", tab.Find("[aria-label='Feed preview']").TextContent);
        Assert.True(Button(tab, "Follow feed").HasAttribute("disabled"));
        Assert.Empty(store.Added);
    }

    private sealed class FakeSourceHelpers(IReadOnlyList<NewsSourceHelperView> helpers) : INewsSourceHelpers
    {
        public IReadOnlyList<NewsSourceHelperView> Helpers => helpers;
        public IReadOnlyList<NewsSourceCandidateView> Candidates { get; set; } = [];
        public Exception? Failure { get; set; }
        public bool AlreadyFollowed { get; set; }
        public List<(string, string)> Resolved { get; } = [];
        public List<string> Previewed { get; } = [];

        public Task<IReadOnlyList<NewsSourceCandidateView>> ResolveAsync(string helperId, string input, CancellationToken ct)
        {
            Resolved.Add((helperId, input));
            return Failure is { } failure ? Task.FromException<IReadOnlyList<NewsSourceCandidateView>>(failure)
                : Task.FromResult(Candidates);
        }

        public Task<NewsFeedPreview> PreviewAsync(string url, CancellationToken ct)
        {
            Previewed.Add(url);
            var label = Candidates.Single(candidate => candidate.Url == url).Label;
            return Task.FromResult(new NewsFeedPreview(url, $"{label} feed", "https://second.example/", AlreadyFollowed));
        }
    }

    private static BunitContext CreateContext(FakeSubscriptions store, FakeOrchestrator? orchestrator = null,
        bool owner = true, FakeCredentials? credentials = null, FakePublishers? publishers = null,
        FakeDigestRuns? digestRuns = null)
    {
        var context = new BunitContext();
        // Wide panes: the layout script reports side-by-side list and detail.
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<INewsSubscriptionStore>(store);
        context.Services.AddSingleton<INewsCredentialSettings>(credentials ?? new FakeCredentials());
        context.Services.AddSingleton<INewsPublisherSettings>(publishers ?? new FakePublishers());
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<INewsDigestRuns>(digestRuns ?? new FakeDigestRuns());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<INewsGroupedDigestReader>(new FakeGroupedDigest());
        context.Services.AddSingleton<INewsPreferenceSettings>(new FakePreferences());
        context.Services.AddSingleton(new PaneRoutes([new NewsPaneView()]));
        context.Services.AddLogging();
        var auth = context.AddAuthorization().SetAuthorized("alice");
        if (owner)
        {
            context.AddCurrentUser(OwnerId);
        }
        return context;
    }

    private sealed class FakeDigestRuns : INewsDigestRuns
    {
        public int Starts { get; private set; }
        public Exception? QueueError { get; init; }

        public Task<NewsDigestStart> StartAsync(CancellationToken ct)
        {
            Starts++;
            return QueueError is { } error ? Task.FromException<NewsDigestStart>(error)
                : Task.FromResult(new NewsDigestStart(new("digest", "news", "Refresh News digest", WorkItemStatus.Queued,
                0, "Queued.", Now, [], [], NewsJobKinds.DigestNews), null));
        }
    }

    private static IRenderedComponent<NewsTab> Render(BunitContext context) =>
        context.Render<NewsTab>(parameters => parameters.Add(p => p.Title, "News").Add(p => p.Context, PaneContext()));

    private static IRenderedComponent<NewsSourcesSettingsTab> RenderSettings(BunitContext context) =>
        context.Render<NewsSourcesSettingsTab>(parameters => parameters.Add(p => p.Title, "News sources").Add(p => p.Context, PaneContext()));

    private static PaneViewContext PaneContext(params WorkItemProgress[] items) => new(items, null, default, default);

    private static string Text<TPane>(IRenderedComponent<TPane> tab) where TPane : ControlPane =>
        System.Text.RegularExpressions.Regex.Replace(string.Concat(tab.Nodes.Select(node => node.TextContent)), @"\s+", " ");

    private static Task Navigate(IRenderedComponent<NewsTab> tab, string text) => tab.InvokeAsync(() => tab.RailItem(text).Click());

    private static Task SelectStory(IRenderedComponent<NewsTab> tab, string title) => tab.InvokeAsync(() =>
        tab.FindAll(".story-row").Single(row => row.TextContent.Contains(title)).Click());

    private static Task SelectFeed(IRenderedComponent<NewsSourcesSettingsTab> tab, string title) => tab.InvokeAsync(() =>
        tab.FindAll(".feed-row").Single(row => row.TextContent.Contains(title)).Click());

    private static AngleSharp.Dom.IElement Button<TPane>(IRenderedComponent<TPane> tab, string text) where TPane : ControlPane =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text || button.GetAttribute("aria-label") == text);

    private sealed class FakePublishers(bool includeConfigured = true) : INewsPublisherSettings
    {
        // The real source is scoped to the signed-in user.
        private readonly Guid owner = OwnerId;

        private readonly NewsPublisherView _api = new("api-news", "API News", "https://api.example", "https://api.example/docs");
        public List<(Guid Owner, string Action, string Publisher)> Calls { get; } = [];
        public List<NewsPublisherView> Added { get; } = [];
        public List<NewsPublisherInput> Inputs { get; } = [];

        public bool CanAddPublishers => true;

        public Task<IReadOnlyList<NewsPublisherView>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsPublisherView>>(includeConfigured ? [Fixture, _api, .. Added] : [.. Added]);

        public Task AddAsync(NewsPublisherInput input, CancellationToken ct)
        {
            Inputs.Add(input);
            if (!input.Origin.StartsWith("https://", StringComparison.Ordinal))
            {
                throw new FeedInputException("This publisher has an invalid origin.");
            }
            Calls.Add((owner, "add", input.Name));
            Added.Add(new NewsPublisherView("custom-1", input.Name, input.Origin, null)
            {
                IsCustom = true, SignInUrl = input.SignInUrl, NavigationOrigins = input.NavigationOrigins
            });
            return Task.CompletedTask;
        }

        public Task UpdateAsync(string publisherId, NewsPublisherInput input, CancellationToken ct)
        {
            Inputs.Add(input);
            Calls.Add((owner, "update", publisherId));
            var index = Added.FindIndex(view => view.Id == publisherId);
            Added[index] = Added[index] with { Name = input.Name, Origin = input.Origin, SignInUrl = input.SignInUrl };
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string publisherId, CancellationToken ct)
        {
            Calls.Add((owner, "remove", publisherId));
            return Task.FromResult(Added.RemoveAll(view => view.Id == publisherId) == 1);
        }
    }

    private sealed class FakeCredentials : INewsCredentialSettings
    {
        // The real source is scoped to the signed-in user.
        private readonly Guid owner = OwnerId;

        public List<NewsCredentialView> Access { get; } = [];
        public Task<IReadOnlyList<NewsCredentialView>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsCredentialView>>(Access.ToList());

        public Task<Guid?> SaveAsync(Guid? subscription, NewsCredentialUse use, string target,
            NewsCredentialInput input, CancellationToken ct)
        {
            Assert.Equal(OwnerId, owner);
            Assert.Equal(NewsCredentialScheme.Bearer, input.Scheme);
            Assert.Equal("synthetic-fixture-token", input.Secret);
            Access.Add(new(subscription!.Value, use, target, NewsCredentialStatus.Connected, false));
            return Task.FromResult(subscription);
        }

        public Task<bool> RevokeAsync(Guid subscription, NewsCredentialUse use, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<bool> SetConsentAsync(Guid subscription, string origin, bool allow, CancellationToken ct)
        {
            var access = Assert.Single(Access);
            Assert.Equal((OwnerId, access.SubscriptionId, access.Origin), (owner, subscription, origin));
            Access[0] = access with { AllowRemoteArticleText = allow };
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSubscriptions(List<NewsSubscriptionView> feeds, List<NewsDigestEntry> digest) : INewsSubscriptionStore
    {
        // The real source is scoped to the signed-in user.
        private readonly Guid owner = OwnerId;

        public List<NewsSubscriptionView> Feeds => feeds;
        public List<Guid> Owners { get; } = [];
        public List<Guid> Listed { get; } = [];
        public List<(Guid, string)> Added { get; } = [];
        public List<Guid> Previewed { get; } = [];
        public List<(Guid, NewsImportPreview)> Confirmed { get; } = [];
        public List<(Guid, Guid, uint, string, string?, bool)> Edits { get; } = [];
        public List<(Guid, Guid)> Removed { get; } = [];
        public Exception? ListFailure { get; set; }
        public Exception? AddFailure { get; set; }
        public NewsImportPreview? Preview { get; set; }
        public NewsEditResult EditResult { get; set; } = NewsEditResult.Updated;
        public TaskCompletionSource? ListGate { get; set; }

        public async Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(CancellationToken ct = default)
        {
            Owners.Add(owner);
            Listed.Add(owner);
            if (ListGate is { } gate)
            {
                await gate.Task;
            }
            return ListFailure is null ? feeds.ToList() : throw ListFailure;
        }

        public Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(CancellationToken ct)
        {
            Owners.Add(owner);
            return Task.FromResult<IReadOnlyList<NewsDigestEntry>>(digest.ToList());
        }

        public Task<Guid?> AddAsync(string url, CancellationToken ct = default)
        {
            if (AddFailure is not null)
            {
                return Task.FromException<Guid?>(AddFailure);
            }

            Added.Add((owner, url));
            if (feeds.Any(feed => feed.FeedUrl == url))
            {
                return Task.FromResult<Guid?>(null);
            }

            var id = Guid.NewGuid();
            feeds.Add(new(id, url, "New feed", null, null, false, null, null, 1));
            return Task.FromResult<Guid?>(id);
        }

        public Task<NewsImportPreview> PreviewAsync(Stream opml, CancellationToken ct = default)
        {
            Previewed.Add(owner);
            return Task.FromResult(Preview!);
        }

        public Task<Guid[]> ConfirmAsync(NewsImportPreview preview, CancellationToken ct = default)
        {
            Confirmed.Add((owner, preview));
            var existing = feeds.Select(feed => feed.FeedUrl).ToHashSet(StringComparer.Ordinal);
            var added = preview.Rows.Where(row => row.Feed is { } feed && existing.Add(feed.Url))
                .Select(row => new NewsSubscriptionView(Guid.NewGuid(), row.Feed!.Url, row.Feed.Metadata.Title,
                    null, row.Group, false, null, null, 1)).ToArray();
            feeds.AddRange(added);
            return Task.FromResult(added.Select(feed => feed.Id).ToArray());
        }

        public Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group, bool paused,
            CancellationToken ct = default)
        {
            Edits.Add((owner, id, version, title, group, paused));
            return Task.FromResult(EditResult);
        }

        public Task<bool> RemoveAsync(Guid id, CancellationToken ct = default)
        {
            Removed.Add((owner, id));
            return Task.FromResult(feeds.RemoveAll(feed => feed.Id == id) == 1);
        }

        public List<NewsOpmlListView> Lists { get; } = [];
        public List<(Guid, string)> Followed { get; } = [];

        public Task<IReadOnlyList<NewsOpmlListView>> ListOpmlAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<NewsOpmlListView>>(Lists.ToList());

        public Task<bool> HasSourcesAsync(CancellationToken ct = default) => Task.FromResult(feeds.Count > 0 || Lists.Count > 0);

        public Task<bool> FollowOpmlAsync(string url, CancellationToken ct = default)
        {
            Followed.Add((owner, url));
            if (Lists.Any(list => list.Url == url))
            {
                return Task.FromResult(false);
            }
            Lists.Add(new(Guid.NewGuid(), url, "Reading list", null, null));
            return Task.FromResult(true);
        }

        public Task<bool> UnfollowOpmlAsync(Guid id, CancellationToken ct = default)
        {
            feeds.RemoveAll(feed => feed.OpmlListId == id);
            return Task.FromResult(Lists.RemoveAll(list => list.Id == id) == 1);
        }

    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];

        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((OwnerId, request));
            return Task.FromResult(new WorkItemProgress(request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0,
                "Queued", Now, [], [], request.Kind));
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);
    }

    private sealed class UnavailableException() : Exception("Saved data is unavailable.");

    private sealed class FakePreferences : INewsPreferenceSettings
    {
        // The real source is scoped to the signed-in user.
        private readonly Guid owner = OwnerId;

        private readonly Dictionary<(NewsPreferenceKind, string), NewsPreferenceWeight> _saved = [];
        public List<(Guid Owner, NewsPreferenceKind Kind, string Value, NewsPreferenceWeight? Weight)> Changes { get; } = [];
        public List<Guid> Resets { get; } = [];
        public Exception? SaveError { get; set; }

        /// <summary>Holds the next list read after taking its snapshot, to simulate a slow read.</summary>
        public TaskCompletionSource? ListGate { get; set; }

        public async Task<IReadOnlyList<NewsPreference>> ListAsync(CancellationToken ct)
        {
            var snapshot = _saved.OrderBy(item => item.Key)
                .Select(item => new NewsPreference(item.Key.Item1, item.Key.Item2, item.Value)).ToArray();
            if (ListGate is { } gate)
            {
                ListGate = null;
                await gate.Task;
            }
            return snapshot;
        }

        public Task<bool> SetAsync(NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight, CancellationToken ct)
        {
            if (SaveError is not null)
            {
                return Task.FromException<bool>(SaveError);
            }
            var normalized = NewsPreferences.Normalize(kind, value)!;
            Changes.Add((owner, kind, normalized, weight));
            if (weight is { } saved)
            {
                _saved[(kind, normalized)] = saved;
            }
            else
            {
                _saved.Remove((kind, normalized));
            }
            return Task.FromResult(true);
        }

        public Task ResetAsync(CancellationToken ct)
        {
            Resets.Add(owner);
            _saved.Clear();
            return Task.CompletedTask;
        }
    }

    private static string[] Statements(IRenderedComponent<NewsTab> tab) =>
        tab.FindAll(".developments li > p:not(.rank-reason):not(.source-preferences)")
            .Select(statement => statement.ChildNodes[0].TextContent.Trim()).ToArray();

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => false;
        public bool IsSavedDataUnavailable(Exception exception) => exception is UnavailableException;
    }
}
