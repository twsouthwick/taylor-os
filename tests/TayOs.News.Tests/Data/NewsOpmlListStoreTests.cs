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
        var original = await scenario.ReadRssStatesAsync();
        scenario.Listed = [Member, Direct, Unreachable];

        // Act
        await scenario.RefreshAsync("pending");

        // Assert
        Assert.Equal("\"v1\"", Assert.Single(original, row => row.OpmlListId == scenario.ListId).ETag);
        var states = await scenario.ReadRssStatesAsync();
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
        var states = await scenario.ReadRssStatesAsync();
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
        var state = Assert.Single(await scenario.ReadRssStatesAsync());
        Assert.Equal((null, Direct), (state.OpmlListId, state.ValidatorUrl));
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private NewsPostgresHost _host = null!;

        public string[] Listed { get; set; } = [Member, Direct];
        public string ListEtag { get; set; } = "\"v1\"";
        public ITayOsUser User { get; private set; } = null!;
        public Guid ListId { get; private set; }

        public static async Task<Scenario> StartAsync(PostgresFixture postgres)
        {
            var scenario = new Scenario { _host = await NewsPostgresHost.CreateAsync(postgres) };
            try
            {
                scenario._host.Respond = request => scenario.Respond(request.RequestUri!);
                scenario.User = await scenario._host.OpenAsync("reader");
                Assert.NotNull(await scenario.User.News.Subscriptions.AddAsync(Direct));
                Assert.True(await scenario.User.News.Subscriptions.FollowOpmlAsync(ListUrl));
                scenario.ListId = Assert.Single(await scenario.User.News.Subscriptions.ListOpmlAsync()).Id;
                await scenario._host.StartWorkerAsync();
                return scenario;
            }
            catch
            {
                await scenario.DisposeAsync();
                throw;
            }
        }

        public async Task RefreshAsync(string run) =>
            Assert.Equal(WorkItemStatus.Completed, (await _host.RefreshAsync(User, run)).Status);

        public Task<List<RssStateRow>> ReadRssStatesAsync() => _host.ReadRssStatesAsync(User);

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

        public ValueTask DisposeAsync() => _host?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
