using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.News;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Panes.Tests.News;

[Trait("Category", "Unit")]
public sealed class NewsComponentTests
{
    private static readonly NewsSubscriptionView Daily = new(Guid.NewGuid(), "https://feeds.example/daily.xml", "Daily feed",
        "https://publisher.example/", "Reading", false, null, null, 3);
    private static readonly NewsSubscriptionView Other = Daily with { Id = Guid.NewGuid(), Title = "Other feed" };
    private static readonly NewsDigestEntry Story = new(Daily.Id, "a", "Story", Daily.Title, "https://publisher.example/a",
        "Excerpt", ArticleAvailability.FeedExcerptOnly, "The publisher requires sign-in or a subscription.");

    [Fact]
    public async Task RailCountsStoriesPerFeedAndHidesEmptyFeeds()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var rail = RenderRail(ui, _ => { });

        // Assert
        Assert.Equal(["Grouped digest", "All stories", "Daily feed"], rail.RailItems().Select(item => item.RailText()));
        Assert.Equal([null, "1", "1"], rail.RailItems().Select(item => item.RailCount()));
        Assert.Equal("All stories", rail.SelectedRailItem().RailText());
    }

    [Fact]
    public async Task ChoosingAFeedInTheRailReportsItsStoriesView()
    {
        // Arrange
        await using var ui = new BunitContext();
        NewsView? chosen = null;
        var rail = RenderRail(ui, view => chosen = view);

        // Act
        await rail.InvokeAsync(() => rail.RailItem("Daily feed").Click());

        // Assert
        Assert.Equal(new NewsView(NewsViewKind.Stories, Daily.Id), chosen);
    }

    [Fact]
    public async Task StoryRowShowsTheSelectedStoryWithItsFeedAndAvailability()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var row = RenderStoryRow(ui, () => { });

        // Assert
        Assert.Equal("true", row.Find("button.story-row").GetAttribute("aria-current"));
        Assert.Equal(("Daily feed", "Story"), (row.Find(".story-row__feed").TextContent, row.Find(".story-row__title").TextContent));
        Assert.Contains("status-chip--neutral", row.Find(".status-chip").ClassList);
    }

    [Fact]
    public async Task StoryRowIsOneSelectableButton()
    {
        // Arrange
        await using var ui = new BunitContext();
        var selected = 0;
        var row = RenderStoryRow(ui, () => selected++);

        // Act
        await row.InvokeAsync(() => row.Find("button").Click());

        // Assert
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task StoryListMarksTheSelectedStory()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var list = RenderStoryList(ui, _ => { });

        // Assert
        Assert.Equal("true", list.Find(".story-row").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task StoryListReportsSelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        NewsDigestEntry? selected = null;
        var list = RenderStoryList(ui, entry => selected = entry);

        // Act
        await list.InvokeAsync(() => list.Find(".story-row").Click());

        // Assert
        Assert.Same(Story, selected);
    }

    [Fact]
    public async Task StoryListSaysExcerptOnlyOncePerSourceInsteadOfOnEveryRow()
    {
        // Arrange
        await using var ui = new BunitContext();
        var full = new NewsDigestEntry(Other.Id, "c", "Full story", Other.Title, null, "Excerpt", ArticleAvailability.FullArticle, null);
        var partial = full with { Key = "d", Title = "Partial story", ArticleStatus = ArticleAvailability.FeedExcerptOnly };
        NewsDigestEntry[] stories = [Story, Story with { Key = "b", ArticleStatus = null }, full, partial];

        // Act
        var list = ui.Render<StoryList>(parameters => parameters.Add(l => l.Model,
            new StoryListData(stories, null, default) { ExcerptOnlyFeeds = NewsLabels.ExcerptOnlyFeeds(stories) }));

        // Assert
        Assert.Equal("Stories from Daily feed are feed excerpts only. Open a story for details.",
            list.Find("[data-state=news-excerpt-only]").TextContent);
        Assert.Equal(["", "", "Full article", "Feed excerpt only"],
            list.FindAll(".story-row").Select(row => row.QuerySelector(".status-chip")?.TextContent ?? ""));
    }

    [Fact]
    public async Task StoryDetailShowsTheFeedExcerptWithoutSignInActions()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = ui.Render<StoryDetail>(parameters => parameters.Add(d => d.Model, new(Story, false)));

        // Assert
        Assert.Equal("Story", detail.Find("h3").TextContent);
        Assert.Contains("Feed excerpt only", detail.Markup);
        Assert.Equal(["Open article"], detail.FindAll("[role=toolbar] a, [role=toolbar] button").Select(action => action.TextContent.Trim()));
    }

    [Fact]
    public async Task ClearingTheStoryDetailAsksForASelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var detail = ui.Render<StoryDetail>(parameters => parameters.Add(d => d.Model, new(Story, false)));

        // Act
        detail.Render(parameters => parameters.Add(d => d.Model, new(null, false)));

        // Assert
        Assert.Contains("Select a story to read it.", detail.Markup);
    }

    [Fact]
    public async Task FeedListMarksTheSelectedFeedAndShowsFailures()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var list = RenderFeedList(ui, _ => { });

        // Assert
        var rows = list.FindAll(".feed-row");
        Assert.Equal("true", rows[0].GetAttribute("aria-current"));
        Assert.Equal("Reading", rows[0].QuerySelector(".feed-row__group")!.TextContent);
        Assert.Equal("Last refresh failed", rows[1].QuerySelector(".feed-row__error")!.TextContent);
    }

    [Fact]
    public async Task ChoosingAFeedInTheFeedListReportsIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        NewsSubscriptionView? selected = null;
        var list = RenderFeedList(ui, feed => selected = feed);

        // Act
        await list.InvokeAsync(() => list.FindAll(".feed-row")[1].Click());

        // Assert
        Assert.Equal(Other.Id, selected!.Id);
    }

    [Fact]
    public async Task FeedDetailOffersEditAndRemoveActionsAlongsideAccess()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = RenderFeedDetail(ui, FeedDetailModel);

        // Assert
        Assert.Equal("Edit subscription", detail.Find("[role=toolbar] button").TextContent);
        Assert.Equal("Remove feed", detail.Find("[data-action=destructive]").TextContent);
        Assert.Single(detail.FindAll(".news-access"));
    }

    [Fact]
    public async Task EditingAFeedSwapsItsActionsAndAccessForTheEditForm()
    {
        // Arrange
        await using var ui = new BunitContext();
        var detail = RenderFeedDetail(ui, FeedDetailModel);

        // Act
        detail.Render(parameters => parameters.Add(d => d.Model, FeedDetailModel with { Editing = true }));

        // Assert
        Assert.Empty(detail.FindAll("[role=toolbar]"));
        Assert.Single(detail.FindAll(".news-edit-form"));
        Assert.Empty(detail.FindAll(".news-access"));
    }

    [Fact]
    public async Task RemovingAFeedAsksForConfirmationInsteadOfShowingAccess()
    {
        // Arrange
        await using var ui = new BunitContext();
        var detail = RenderFeedDetail(ui, FeedDetailModel);

        // Act
        detail.Render(parameters => parameters.Add(d => d.Model, FeedDetailModel with { Removing = true }));

        // Assert
        Assert.Contains("Remove this feed from future digests?", detail.Find("[role=group]").TextContent);
        Assert.Empty(detail.FindAll(".news-access"));
    }

    [Fact]
    public async Task FeedEditFormSubmitsTheVersionItOpenedWith()
    {
        // Arrange
        await using var ui = new BunitContext();
        FeedEdit? saved = null;
        var form = ui.Render<FeedEditForm>(parameters => parameters.Add(f => f.Feed, Daily).Add(f => f.OnSave, edit => saved = edit));
        form.Render(parameters => parameters.Add(f => f.Feed, Daily with { Version = 9 }));
        await form.InvokeAsync(() => form.Find("input[type=checkbox]").Change(true));

        // Act
        await form.InvokeAsync(() => form.Find("form").Submit());

        // Assert
        Assert.Equal(new FeedEdit(Daily.Version, Daily.Title, Daily.Group, true), saved);
    }

    [Fact]
    public async Task CredentialFormShowsALockedTarget()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var form = RenderCredentialForm(ui, _ => { });

        // Assert
        Assert.Equal("Feed credentials", form.Find("h4").TextContent);
        Assert.True(form.Find("input[type=url]").HasAttribute("readonly"));
    }

    [Fact]
    public async Task CredentialFormNeverRendersTheSecretAndSubmitsTheChosenScheme()
    {
        // Arrange
        await using var ui = new BunitContext();
        CredentialSubmission? saved = null;
        var form = RenderCredentialForm(ui, submission => saved = submission);
        await form.InvokeAsync(() => form.Find("input[autocomplete=off]").Change("alice"));
        await form.InvokeAsync(() => form.Find("input[type=password]").Change("synthetic-secret"));

        // Act
        await form.InvokeAsync(() => form.Find("form").Submit());

        // Assert
        Assert.DoesNotContain("synthetic-secret", form.Markup);
        Assert.Equal(Daily.FeedUrl, saved!.Target);
        Assert.Equal(new NewsCredentialInput(NewsCredentialScheme.Basic, "alice", "synthetic-secret"), saved.Input);
    }

    [Fact]
    public async Task FeedAccessOffersConsentOnlyForConnectedArticleCredentials()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var access = RenderFeedAccess(ui, _ => { });

        // Assert
        Assert.Equal(["Add feed credentials", "Reconnect article access", "Revoke article access", "Allow full article text for AI summaries"],
            access.FindAll("button").Select(button => button.TextContent.Trim()));
    }

    [Fact]
    public async Task AllowingFullArticleTextReportsTheArticleCredential()
    {
        // Arrange
        await using var ui = new BunitContext();
        NewsCredentialView? consent = null;
        var access = RenderFeedAccess(ui, value => consent = value);

        // Act
        await access.InvokeAsync(() => access.FindAll("button")[3].Click());

        // Assert
        Assert.Same(ArticleCredential, consent);
    }

    [Fact]
    public async Task PublisherCardOffersNoSignIn()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var card = RenderPublisherCard(ui, () => { });

        // Assert
        Assert.Contains("The digest uses feed excerpts for Fixture News articles.", card.Markup);
        Assert.Equal(["Edit Fixture News", "Remove Fixture News"], card.FindAll("button").Select(button => button.TextContent));
    }

    [Fact]
    public async Task RemovingAPublisherStartsItsRemoval()
    {
        // Arrange
        await using var ui = new BunitContext();
        var removing = 0;
        var card = RenderPublisherCard(ui, () => removing++);

        // Act
        await card.InvokeAsync(() => card.FindAll("button")[1].Click());

        // Assert
        Assert.Equal(1, removing);
    }

    private static readonly NewsCredentialView ArticleCredential =
        new(Daily.Id, NewsCredentialUse.Article, "https://publisher.example", NewsCredentialStatus.Connected, false);

    private static IRenderedComponent<StoryRow> RenderStoryRow(BunitContext ui, Action selected) =>
        ui.Render<StoryRow>(parameters => parameters
            .Add(r => r.Entry, Story).Add(r => r.Selected, true).Add(r => r.OnSelected, selected));

    private static IRenderedComponent<StoryList> RenderStoryList(BunitContext ui, Action<NewsDigestEntry> selected) =>
        ui.Render<StoryList>(parameters => parameters.Add(l => l.Model,
            new([Story], (Daily.Id, "a"), Callback(selected))));

    private static IRenderedComponent<FeedList> RenderFeedList(BunitContext ui, Action<NewsSubscriptionView> selected) =>
        ui.Render<FeedList>(parameters => parameters.Add(l => l.Model,
            new([Daily, Other with { RefreshError = "HTTP 500" }], Daily.Id, Callback(selected),
                new("Refresh feeds", default))));

    private static IRenderedComponent<CredentialForm> RenderCredentialForm(BunitContext ui, Action<CredentialSubmission> saved) =>
        ui.Render<CredentialForm>(parameters => parameters
            .Add(f => f.Use, NewsCredentialUse.Feed).Add(f => f.Target, Daily.FeedUrl).Add(f => f.TargetLocked, true)
            .Add(f => f.OnSave, saved));

    private static IRenderedComponent<FeedAccess> RenderFeedAccess(BunitContext ui, Action<NewsCredentialView> consent) =>
        ui.Render<FeedAccess>(parameters => parameters
            .Add(a => a.Feed, Daily).Add(a => a.ArticleCredential, ArticleCredential).Add(a => a.OnConsent, consent));

    private static IRenderedComponent<PublisherCard> RenderPublisherCard(BunitContext ui, Action removing) =>
        ui.Render<PublisherCard>(parameters => parameters
            .Add(c => c.Publisher, new NewsPublisherView("p", "Fixture News", "https://publisher.example", null) { IsCustom = true })
            .Add(c => c.OnStartRemove, removing));

    private static readonly FeedDetailData FeedDetailModel = new(Daily, false, null, false, false);

    private static IRenderedComponent<NewsRail> RenderRail(BunitContext ui, Action<NewsView> chosen) =>
        ui.Render<NewsRail>(parameters => parameters.Add(r => r.Model,
            new([Daily, Other], [Story], NewsView.AllStories, Callback(chosen))));

    private static IRenderedComponent<FeedDetail> RenderFeedDetail(BunitContext ui, FeedDetailData model) =>
        ui.Render<FeedDetail>(parameters => parameters.Add(d => d.Model, model));

    private static EventCallback<T> Callback<T>(Action<T> handler) => EventCallback.Factory.Create(new object(), handler);
}
