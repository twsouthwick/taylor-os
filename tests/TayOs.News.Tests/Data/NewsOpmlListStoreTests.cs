using System.Net;
using System.Net.Http.Headers;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Data.IntegrationTests;

/// <summary>
/// The database side of syncing a followed list: validators and RSS state the store keeps or removes. The list's
/// orchestration is covered by the unit-level <c>NewsOpmlSyncJobTests</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class NewsOpmlListStoreTests(PostgresFixture postgres)
{
    private const string ListUrl = "https://lists.example/reading.opml";
    private const string Member = "https://member.example/feed";
    private const string Direct = "https://direct.example/feed";
    private const string Unreachable = "https://unreachable.example/feed";

    [PostgresFact]
    public async Task AListReadWithAnUncheckedFeedDropsTheListsSavedValidators()
    {
        // Arrange
        await using var scenario = await Scenario.StartAsync(postgres);
        await scenario.RefreshAsync("first");
        await using (var db = scenario.Database())
        {
            Assert.Equal("\"v1\"", Assert.Single(await ReadRssStatesAsync(db), row => row.OpmlListId == scenario.ListId).ETag);
        }
        scenario.Listed = [Member, Direct, Unreachable];

        // Act
        await scenario.RefreshAsync("pending");

        // Assert
        await using var after = scenario.Database();
        var states = await ReadRssStatesAsync(after);
        Assert.DoesNotContain(states, row => row.OpmlListId == scenario.ListId);
        Assert.Contains(states, row => row.ValidatorUrl == Member);
        Assert.Contains(states, row => row.ValidatorUrl == Direct);
    }

    [PostgresFact]
    public async Task AFeedTheListNoLongerNamesLosesItsStateWhileTheDirectFeedKeepsIts()
    {
        // Arrange
        await using var scenario = await Scenario.StartAsync(postgres);
        await scenario.RefreshAsync("first");
        scenario.Listed = [Direct];
        scenario.ListEtag = "\"v2\"";

        // Act
        await scenario.RefreshAsync("dropped");

        // Assert
        Assert.Equal([Direct], (await scenario.User.News.Subscriptions.ListAsync()).Select(feed => feed.FeedUrl));
        await using var db = scenario.Database();
        var states = await ReadRssStatesAsync(db);
        Assert.DoesNotContain(states, row => row.ValidatorUrl == Member);
        Assert.Equal("\"v2\"", Assert.Single(states, row => row.OpmlListId == scenario.ListId).ETag);
        Assert.Null(Assert.Single(states, row => row.ValidatorUrl == Direct).OpmlListId);
    }

    [PostgresFact]
    public async Task UnfollowingAListRemovesItsStateAndItsFeedsStateButKeepsTheDirectFeeds()
    {
        // Arrange
        await using var scenario = await Scenario.StartAsync(postgres);
        await scenario.RefreshAsync("first");

        // Act
        var removed = await scenario.User.News.Subscriptions.UnfollowOpmlAsync(scenario.ListId);

        // Assert
        Assert.True(removed);
        Assert.Equal([Direct], (await scenario.User.News.Subscriptions.ListAsync()).Select(feed => feed.FeedUrl));
        await using var db = scenario.Database();
        var state = Assert.Single(await ReadRssStatesAsync(db));
        Assert.Equal((null, Direct), (state.OpmlListId, state.ValidatorUrl));
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> owned = [];
        private OwnerContexts contexts = null!;
        private Guid owner;

        public string[] Listed { get; set; } = [Member, Direct];
        public string ListEtag { get; set; } = "\"v1\"";
        public ITayOsUser User { get; private set; } = null!;
        public Guid ListId { get; private set; }

        public static async Task<Scenario> StartAsync(PostgresFixture postgres)
        {
            var scenario = new Scenario();
            try
            {
                await scenario.InitializeAsync(postgres);
                return scenario;
            }
            catch
            {
                await scenario.DisposeAsync();
                throw;
            }
        }

        private async Task InitializeAsync(PostgresFixture postgres)
        {
            var database = await postgres.CreateNewsMigratedAsync();
            owned.Add(database);
            var factory = database.CreateNewsContextFactory();
            contexts = new OwnerContexts(factory);
            owner = await CreateOwnerAsync(factory, "reader");
            var fetcher = TestFetchers.FakeFetcher((request, _) => Task.FromResult(Respond(request.RequestUri!)));
            var services = JobServices(factory, fetcher).BuildServiceProvider();
            owned.Add(services);
            var user = await services.OpenNewsUserAsync(owner);
            owned.Add(user);
            User = user;
            Assert.NotNull(await User.News.Subscriptions.AddAsync(Direct));
            Assert.True(await User.News.Subscriptions.FollowOpmlAsync(ListUrl));
            ListId = Assert.Single(await User.News.Subscriptions.ListOpmlAsync()).Id;
            owned.Add(await StartWorkerAsync(services));
        }

        public async Task RefreshAsync(string run)
        {
            var job = await User.Jobs.QueueAsync(Request(run));
            Assert.Equal(WorkItemStatus.Completed, (await WaitAsync(User, job.Id, item => item.IsTerminal)).Status);
        }

        public TayOsDbContext Database() => contexts.CreateDbContext(owner);

        private HttpResponseMessage Respond(Uri uri)
        {
            if (uri.AbsoluteUri == ListUrl)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"""
                        <opml version="2.0"><head><title>Reading list</title></head><body>
                        {string.Concat(Listed.Select(url => $"<outline xmlUrl=\"{url}\"/>"))}
                        </body></opml>
                        """)
                };
                response.Headers.ETag = new EntityTagHeaderValue(ListEtag);
                return response;
            }
            return uri.AbsoluteUri == Unreachable
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : RssResponse(uri.Host, "Excerpt");
        }

        public async ValueTask DisposeAsync()
        {
            for (var i = owned.Count - 1; i >= 0; i--)
            {
                await owned[i].DisposeAsync();
            }
        }
    }
}
