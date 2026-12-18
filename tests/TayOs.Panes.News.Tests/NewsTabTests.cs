using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Panes.News.Tests;

[Trait("Category", "Unit")]
public sealed class NewsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly NewsSubscriptionView Daily = new(Guid.NewGuid(), "https://feeds.example/daily.xml", "Daily feed",
        "https://publisher.example/", "Reading", false, Now.AddHours(-1), null, 3);
    private static readonly NewsSubscriptionView Paused = new(Guid.NewGuid(), "https://feeds.example/paused.xml", "Paused feed",
        null, null, true, null, "The feed server returned HTTP 503.", 1);

    [Fact]
    public async Task RendersOwnerScopedSubscriptionsAndDigest()
    {
        var store = new FakeSubscriptions([Daily, Paused],
        [
            new(Daily.Id, "a", "Linked story", "Daily feed", "https://publisher.example/a", "Short excerpt",
                ArticleAvailability.FullArticle, "Saved the full article."),
            new(Daily.Id, "b", "Unlinked story", "Daily feed", null, null, null, null)
        ]);
        await using var context = CreateContext(store);

        var tab = Render(context);

        Assert.Equal([OwnerId], store.Owners.Distinct());
        var feeds = tab.FindAll("li.news-feed").ToArray();
        Assert.Contains(feeds, item => item.TextContent.Contains("Daily feed")
            && item.QuerySelector(".news-badge")?.TextContent == "Active" && item.TextContent.Contains("Group: Reading"));
        Assert.Contains(feeds, item => item.TextContent.Contains("Paused feed")
            && item.QuerySelector(".news-badge")?.TextContent == "Paused"
            && item.TextContent.Contains("Last successful refresh: Never")
            && item.TextContent.Contains("Last refresh failed: The feed server returned HTTP 503."));
        var link = tab.Find("a[href='https://publisher.example/a']");
        Assert.Equal(("Linked story", "noreferrer", "_blank"), (link.TextContent, link.GetAttribute("rel"), link.GetAttribute("target")));
        Assert.Contains("Full article: Saved the full article.", Text(tab));
        Assert.Equal("Short excerpt", tab.Find(".news-excerpt").TextContent);
        Assert.Contains("Unavailable: The article has not been checked yet.", Text(tab));
    }

    [Fact]
    public async Task RefreshQueuesAnOwnerScopedJobAndAnActiveJobDisablesIt()
    {
        var store = new FakeSubscriptions([Daily], []);
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(store, orchestrator);
        var tab = Render(context);

        await tab.InvokeAsync(() => Button(tab, "Refresh feeds").Click());

        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((NewsRefreshRequest.Source, NewsRefreshRequest.Title, JobKind.RefreshNews), (request.Source, request.Title, request.Kind));
        Assert.Contains("Refresh requested. See Workstreams for details.", tab.Find("[role=status]").TextContent);

        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            new WorkItemProgress("refresh", NewsRefreshRequest.Source, NewsRefreshRequest.Title, WorkItemStatus.Running, 50,
                "Checking 1 feed.", Now, [], [], JobKind.RefreshNews))));

        Assert.True(Button(tab, "Refresh feeds").HasAttribute("disabled"));
        Assert.Contains("Refresh running: Checking 1 feed.", tab.Markup);
    }

    [Fact]
    public async Task RefreshIsDisabledWithoutAnActiveFeed()
    {
        await using var context = CreateContext(new FakeSubscriptions([Paused], []));

        var tab = Render(context);

        Assert.True(Button(tab, "Refresh feeds").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AddingAFeedReportsDuplicatesAndRejectedInput()
    {
        var store = new FakeSubscriptions([], []);
        await using var context = CreateContext(store);
        var tab = Render(context);
        Assert.Contains("You don't follow any feeds yet.", tab.Markup);

        await tab.InvokeAsync(() => tab.Find("input[type=url]").Change("https://feeds.example/new.xml"));
        await tab.InvokeAsync(() => tab.Find("form").Submit());
        Assert.Equal((OwnerId, "https://feeds.example/new.xml"), Assert.Single(store.Added));
        Assert.Equal([OwnerId, OwnerId], store.Listed);
        Assert.Equal("Feed added.", tab.Find("[role=status]").TextContent);
        Assert.Contains("New feed", tab.Markup);

        await tab.InvokeAsync(() => tab.Find("input[type=url]").Change("https://feeds.example/new.xml"));
        await tab.InvokeAsync(() => tab.Find("form").Submit());
        Assert.Equal("You already follow this feed.", tab.Find("[role=status]").TextContent);

        store.AddFailure = new FeedInputException("Destination blocked.");
        await tab.InvokeAsync(() => tab.Find("input[type=url]").Change("http://127.0.0.1/feed.xml"));
        await tab.InvokeAsync(() => tab.Find("form").Submit());
        Assert.Equal("Destination blocked.", tab.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task OpmlPreviewSavesNothingUntilConfirmed()
    {
        var store = new FakeSubscriptions([], []);
        store.Preview = new NewsImportPreview(OwnerId,
        [
            new(1, "https://feeds.example/daily.xml", "Reading", ImportDisposition.New, "Valid feed, ready to import.",
                new ValidatedFeed("https://feeds.example/daily.xml", new FeedMetadata("Daily feed", null))),
            new(2, "https://feeds.example/daily.xml", "Reading", ImportDisposition.Duplicate, "Already listed in entry 1."),
            new(3, null, null, ImportDisposition.Rejected, "Destination blocked.")
        ]);
        await using var context = CreateContext(store);
        var tab = Render(context);
        var file = InputFileContent.CreateFromText("<opml/>", "reading.opml");

        tab.FindComponent<InputFile>().UploadFiles(file);
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));
        Assert.Contains("1 new, 1 duplicate, 1 rejected. Nothing has been saved.", Text(tab));
        Assert.Contains("Entry 3: Rejected — Destination blocked.", Text(tab));
        Assert.Equal([OwnerId], store.Previewed);

        await tab.InvokeAsync(() => Button(tab, "Cancel import").Click());
        Assert.DoesNotContain("OPML preview", tab.Markup);
        Assert.Equal("Import canceled. No feeds were saved.", tab.Find("[role=status]").TextContent);
        Assert.Empty(store.Confirmed);

        tab.FindComponent<InputFile>().UploadFiles(file);
        tab.WaitForAssertion(() => Assert.Contains("OPML preview", tab.Markup));
        await tab.InvokeAsync(() => Button(tab, "Confirm import").Click());

        Assert.Equal((OwnerId, store.Preview), Assert.Single(store.Confirmed));
        Assert.Equal("Imported 1 feeds.", tab.Find("[role=status]").TextContent);
        Assert.Contains("Daily feed", tab.Markup);
    }

    [Fact]
    public async Task EditSendsTheOpenedVersionAndReportsConflicts()
    {
        var store = new FakeSubscriptions([Daily], []) { EditResult = NewsEditResult.Conflict };
        await using var context = CreateContext(store);
        var tab = Render(context);

        await tab.InvokeAsync(() => Button(tab, "Edit subscription").Click());
        await tab.InvokeAsync(() => tab.Find("input[maxlength='256'][required]").Change("Renamed"));
        await tab.InvokeAsync(() => tab.Find("input[type=checkbox]").Change(true));
        await tab.InvokeAsync(() => Button(tab, "Save changes").Click());

        Assert.Equal((OwnerId, Daily.Id, Daily.Version, "Renamed", "Reading", true), Assert.Single(store.Edits));
        Assert.Contains("This feed changed in another tab", tab.Find("[role=status]").TextContent);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent == "Save changes");
    }

    [Fact]
    public async Task RemovalNeedsConfirmation()
    {
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store);
        var tab = Render(context);

        await tab.InvokeAsync(() => Button(tab, "Remove feed").Click());
        Assert.Contains("Remove this feed from future digests?", tab.Markup);
        await tab.InvokeAsync(() => Button(tab, "Cancel removal").Click());
        Assert.Empty(store.Removed);

        await tab.InvokeAsync(() => Button(tab, "Remove feed").Click());
        await tab.InvokeAsync(() => Button(tab, "Confirm removal").Click());

        Assert.Equal((OwnerId, Daily.Id), Assert.Single(store.Removed));
        Assert.Equal("Feed removed.", tab.Find("[role=status]").TextContent);
        Assert.Contains("You don't follow any feeds yet.", tab.Markup);
    }

    [Fact]
    public async Task UnavailableSavedDataOffersARetry()
    {
        var store = new FakeSubscriptions([Daily], []) { ListFailure = new UnavailableException() };
        await using var context = CreateContext(store);
        var tab = Render(context);

        Assert.Equal("Unable to access subscriptions. Try again.", tab.Find("[role=alert]").TextContent);

        store.ListFailure = null;
        await tab.InvokeAsync(() => Button(tab, "Retry loading subscriptions").Click());

        Assert.Empty(tab.FindAll("[role=alert]"));
        Assert.Contains("Daily feed", tab.Markup);
    }

    [Fact]
    public async Task SignedOutUsersSeeNoSubscriptions()
    {
        var store = new FakeSubscriptions([Daily], []);
        await using var context = CreateContext(store, owner: false);

        var tab = Render(context);

        Assert.Equal("Sign in to manage subscriptions.", tab.Find("[role=alert]").TextContent);
        Assert.Empty(store.Owners);
        Assert.Empty(tab.FindAll("button"));
    }

    [Fact]
    public async Task CredentialInputIsNotRenderedAndRemoteArticleTextRequiresOptIn()
    {
        const string token = "synthetic-fixture-token";
        var entry = new NewsDigestEntry(Daily.Id, "a", "Protected story", Daily.Title, "https://publisher.example/story",
            "Public excerpt", ArticleAvailability.FullArticle, "Retrieved.", "https://publisher.example");
        var settings = new FakeCredentials();
        await using var context = CreateContext(new FakeSubscriptions([Daily], [entry]), credentials: settings);
        var tab = Render(context);
        Assert.Contains("Feed excerpt only for AI summaries.", Text(tab));

        await tab.InvokeAsync(() => Button(tab, "Add article credentials").Click());
        await tab.InvokeAsync(() => tab.Find(".news-credential-form input[type=url]").Change("https://publisher.example"));
        await tab.InvokeAsync(() => tab.Find(".news-credential-form select").Change("Bearer"));
        await tab.InvokeAsync(() => tab.Find(".news-credential-form input[type=password]").Change(token));
        Assert.DoesNotContain(token, tab.Markup);
        await tab.InvokeAsync(() => tab.Find(".news-credential-form").Submit());

        Assert.DoesNotContain(token, tab.Markup);
        Assert.Contains("GitHub Copilot's remote model", Text(tab));
        Assert.False(Assert.Single(settings.Access).AllowRemoteArticleText);
        await tab.InvokeAsync(() => Button(tab, "Allow full article text for AI summaries").Click());
        Assert.True(Assert.Single(settings.Access).AllowRemoteArticleText);
        Assert.DoesNotContain("Feed excerpt only for AI summaries.", Text(tab));
        await tab.InvokeAsync(() => Button(tab, "Use excerpts only").Click());
        Assert.Contains("Feed excerpt only for AI summaries.", Text(tab));
    }

    [Fact]
    public async Task PublisherSignInRunsThroughTheBrowserWindowAndKeepsConsentSeparate()
    {
        var entry = new NewsDigestEntry(Daily.Id, "a", "Locked story", Daily.Title, "https://publisher.example/story",
            "Public excerpt", ArticleAvailability.SignInRequired, "Sign in to Fixture News again.", "https://publisher.example",
            ArticlePublisherId: "fixture-news");
        var publishers = new FakePublishers();
        await using var context = CreateContext(new FakeSubscriptions([Daily], [entry]), publishers: publishers);
        var tab = Render(context);
        Assert.Contains("Publisher sign-in", Text(tab));
        Assert.Contains("About the API", tab.Markup);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("API News"));

        await tab.InvokeAsync(() => tab.FindAll("button").First(button => button.TextContent.Trim() == "Reconnect Fixture News").Click());
        Assert.Equal([(OwnerId, "start", "fixture-news")], publishers.Calls);
        Assert.Contains("Finish signing in to Fixture News", Text(tab));
        await tab.InvokeAsync(() => Button(tab, "Finish sign-in").Click());
        Assert.Contains("Signed in to Fixture News.", tab.Find("[role=status]").TextContent);
        Assert.Contains("Feed excerpt only for AI summaries.", Text(tab));

        await tab.InvokeAsync(() => Button(tab, "Allow full article text for AI summaries").Click());
        Assert.DoesNotContain("Feed excerpt only for AI summaries.", Text(tab));
        await tab.InvokeAsync(() => Button(tab, "Sign out of Fixture News").Click());
        Assert.Equal(["start", "finish", "consent", "sign-out"], publishers.Calls.Select(call => call.Action));
        Assert.Contains("Signed out of Fixture News and the saved session deleted.", tab.Find("[role=status]").TextContent);
    }
    [Fact]
    public async Task WithoutTheBrowserWorkerASavedSessionCanStillBeSignedOutAndItsConsentWithdrawn()
    {
        var publishers = new FakePublishers(Fixture with
        {
            Status = NewsCredentialStatus.Connected, AllowRemoteArticleText = true, SignInAvailable = false
        });
        await using var context = CreateContext(new FakeSubscriptions([Daily], []), publishers: publishers);
        var tab = Render(context);

        Assert.Contains("Sign-in is unavailable because the browser worker isn't running.", Text(tab));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() is "Sign in again" or "Sign in to Fixture News");
        await tab.InvokeAsync(() => Button(tab, "Use excerpts only").Click());
        await tab.InvokeAsync(() => Button(tab, "Sign out of Fixture News").Click());

        Assert.Equal(["consent", "sign-out"], publishers.Calls.Select(call => call.Action));
    }

    [Fact]
    public async Task ArticlesReadWithFeedCredentialsReconnectThoseCredentialsNotBrowserSignIn()
    {
        // Refresh prefers the feed's article credentials for their origin, so browser sign-in wouldn't restore these.
        NewsDigestEntry[] digest =
        [
            new(Daily.Id, "a", "Expired token story", Daily.Title, "https://publisher.example/a", "Excerpt",
                ArticleAvailability.SignInRequired, "Reconnect article access.", "https://publisher.example"),
            new(Daily.Id, "b", "Unchecked story", Daily.Title, "https://publisher.example/b", "Excerpt",
                ArticleAvailability.SignInRequired, "Sign in required.", null)
        ];
        var credentials = new FakeCredentials();
        credentials.Access.Add(new(Daily.Id, NewsCredentialUse.Article, "https://publisher.example", NewsCredentialStatus.SignInRequired, false));
        await using var context = CreateContext(new FakeSubscriptions([Daily], [.. digest]), credentials: credentials);
        var tab = Render(context);

        foreach (var story in new[] { "Expired token story", "Unchecked story" })
        {
            var item = tab.FindAll("li").Single(li => li.TextContent.Contains(story));
            Assert.Equal(["Reconnect article access"], item.QuerySelectorAll("button").Select(button => button.TextContent.Trim()));
        }
    }

    private static readonly NewsPublisherView Fixture =
        new("fixture-news", "Fixture News", "https://publisher.example", null, null, false, false, true);

    private static BunitContext CreateContext(FakeSubscriptions store, FakeOrchestrator? orchestrator = null,
        bool owner = true, FakeCredentials? credentials = null, FakePublishers? publishers = null)
    {
        var context = new BunitContext();
        context.Services.AddSingleton<INewsSubscriptionStore>(store);
        context.Services.AddSingleton<INewsCredentialSettings>(credentials ?? new FakeCredentials());
        context.Services.AddSingleton<INewsPublisherSignIn>(publishers ?? new FakePublishers());
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddLogging();
        var auth = context.AddAuthorization().SetAuthorized("alice");
        if (owner)
        {
            auth.SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        }
        return context;
    }

    private static IRenderedComponent<NewsTab> Render(BunitContext context) =>
        context.Render<NewsTab>(parameters => parameters.Add(p => p.Context, PaneContext()));

    private static PaneViewContext PaneContext(params WorkItemProgress[] items) => new(items, null, default, default);

    private static string Text(IRenderedComponent<NewsTab> tab) =>
        System.Text.RegularExpressions.Regex.Replace(tab.Find("section").TextContent, @"\s+", " ");

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<NewsTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class FakePublishers(NewsPublisherView? fixture = null) : INewsPublisherSignIn
    {
        private NewsPublisherView _fixture = fixture ?? Fixture;
        private readonly NewsPublisherView _api = new("api-news", "API News", "https://api.example", "https://api.example/docs", null,
            false, false, false);
        public List<(Guid Owner, string Action, string Publisher)> Calls { get; } = [];

        public Task<List<NewsPublisherView>> ListAsync(Guid owner, CancellationToken ct) => Task.FromResult(new List<NewsPublisherView> { _fixture, _api });

        public Task StartAsync(Guid owner, string publisherId, CancellationToken ct) => Record(owner, "start", publisherId,
            _fixture with { SignInPending = true });

        public Task FinishAsync(Guid owner, string publisherId, CancellationToken ct) => Record(owner, "finish", publisherId,
            _fixture with { SignInPending = false, Status = NewsCredentialStatus.Connected });

        public Task CancelAsync(Guid owner, string publisherId, CancellationToken ct) => Record(owner, "cancel", publisherId,
            _fixture with { SignInPending = false });

        public async Task<bool> SignOutAsync(Guid owner, string publisherId, CancellationToken ct)
        {
            await Record(owner, "sign-out", publisherId, _fixture with { Status = null, AllowRemoteArticleText = false });
            return true;
        }

        public async Task<bool> SetConsentAsync(Guid owner, string publisherId, bool allow, CancellationToken ct)
        {
            await Record(owner, "consent", publisherId, _fixture with { AllowRemoteArticleText = allow });
            return true;
        }

        private Task Record(Guid owner, string action, string publisherId, NewsPublisherView next)
        {
            Calls.Add((owner, action, publisherId));
            _fixture = next;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCredentials : INewsCredentialSettings
    {
        public List<NewsCredentialView> Access { get; } = [];
        public Task<List<NewsCredentialView>> ListAsync(Guid owner, CancellationToken ct) => Task.FromResult(Access.ToList());

        public Task<bool> SaveAsync(Guid owner, Guid? subscription, NewsCredentialUse use, string target,
            NewsCredentialInput input, CancellationToken ct)
        {
            Assert.Equal(OwnerId, owner);
            Assert.Equal(NewsCredentialScheme.Bearer, input.Scheme);
            Assert.Equal("synthetic-fixture-token", input.Secret);
            Access.Add(new(subscription!.Value, use, target, NewsCredentialStatus.Connected, false));
            return Task.FromResult(true);
        }

        public Task<bool> RevokeAsync(Guid owner, Guid subscription, NewsCredentialUse use, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<bool> SetConsentAsync(Guid owner, Guid subscription, string origin, bool allow, CancellationToken ct)
        {
            var access = Assert.Single(Access);
            Assert.Equal((OwnerId, access.SubscriptionId, access.Origin), (owner, subscription, origin));
            Access[0] = access with { AllowRemoteArticleText = allow };
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSubscriptions(List<NewsSubscriptionView> feeds, List<NewsDigestEntry> digest) : INewsSubscriptionStore
    {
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

        public Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default)
        {
            Owners.Add(owner);
            Listed.Add(owner);
            return ListFailure is null ? Task.FromResult(feeds.ToList()) : Task.FromException<List<NewsSubscriptionView>>(ListFailure);
        }

        public Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct)
        {
            Owners.Add(owner);
            return Task.FromResult(digest.ToList());
        }

        public Task<bool> AddAsync(Guid owner, string url, CancellationToken ct = default)
        {
            if (AddFailure is not null)
            {
                return Task.FromException<bool>(AddFailure);
            }

            Added.Add((owner, url));
            if (feeds.Any(feed => feed.FeedUrl == url))
            {
                return Task.FromResult(false);
            }

            feeds.Add(new(Guid.NewGuid(), url, "New feed", null, null, false, null, null, 1));
            return Task.FromResult(true);
        }

        public Task<NewsImportPreview> PreviewAsync(Guid owner, Stream opml, CancellationToken ct = default)
        {
            Previewed.Add(owner);
            return Task.FromResult(Preview!);
        }

        public Task<int> ConfirmAsync(Guid owner, NewsImportPreview preview, CancellationToken ct = default)
        {
            Confirmed.Add((owner, preview));
            var rows = preview.Rows.Where(row => row.Feed is not null).ToArray();
            feeds.AddRange(rows.Select(row => new NewsSubscriptionView(Guid.NewGuid(), row.Feed!.Url, row.Feed.Metadata.Title,
                null, row.Group, false, null, null, 1)));
            return Task.FromResult(rows.Length);
        }

        public Task<NewsEditResult> EditAsync(Guid owner, Guid id, uint version, string title, string? group, bool paused,
            CancellationToken ct = default)
        {
            Edits.Add((owner, id, version, title, group, paused));
            return Task.FromResult(EditResult);
        }

        public Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default)
        {
            Removed.Add((owner, id));
            return Task.FromResult(feeds.RemoveAll(feed => feed.Id == id) == 1);
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];

        public Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((ownerId, request));
            return Task.FromResult(new WorkItemProgress(request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0,
                "Queued", Now, [], [], request.Kind));
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);
    }

    private sealed class UnavailableException() : Exception("Saved data is unavailable.");

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => false;
        public bool IsSavedDataUnavailable(Exception exception) => exception is UnavailableException;
    }
}
