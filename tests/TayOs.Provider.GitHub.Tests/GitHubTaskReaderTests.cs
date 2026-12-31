using System.Net;
using System.Text.Json;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.GitHub.Tests;

[Trait("Category", "Unit")]
public sealed class GitHubTaskReaderTests
{
    private const string PrivateRepositories = "github.private-repos";
    private static readonly TaskListKey Assigned = new("alias", "assigned-issues");
    private static readonly TaskListKey Reviews = new("alias", "review-requests");

    [Fact]
    public async Task SearchesAssignedIssuesAndReviewRequestsAndChecksEachRepositoryOncePerRefresh()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(), Search(Hit(1), Hit(2, "internal"), Hit(3, "private")),
            Json("""{"visibility":"public"}"""), Json("""{"visibility":"internal"}"""), Json("""{"visibility":"private"}"""),
            Search(Hit(4, pull: true)));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var features = GitHubTestServices.Bind(host.Services, access: TasksAccountAccess.Read);
        var reader = Assert.IsAssignableFrom<ITaskReadFeature>(features.Get<ITaskReadFeature>());

        // Act
        var lists = await ReadSnapshotAsync(reader);

        // Assert
        Assert.Collection(lists,
            assigned =>
            {
                Assert.Equal(new(Assigned, "Assigned issues"), assigned.List);
                var item = Assert.Single(assigned.Items);
                Assert.Equal(new(Assigned, "1"), item.Key);
                Assert.Equal("Task 1", item.Fields.Title);
                Assert.Equal("octocat/public", item.Fields.Notes);
                Assert.True(item.Fields.Due is DateDue { Date: var date } && date == new DateOnly(2027, 1, 2));
                Assert.Equal(new Uri("https://github.com/octocat/public/issues/1"), item.Link);
                Assert.False(item.IsCompleted);
            },
            reviews =>
            {
                Assert.Equal(new(Reviews, "Review requests"), reviews.List);
                var item = Assert.Single(reviews.Items);
                Assert.Null(item.Fields.Due);
                Assert.Equal(new Uri("https://github.com/octocat/public/pull/4"), item.Link);
            });
        var requests = api.Requests.Select(request => Uri.UnescapeDataString(request.RequestUri!.PathAndQuery)).ToArray();
        Assert.Equal(6, requests.Length);
        Assert.Contains("/search/issues?q=is:open is:issue assignee:octocat is:public&sort=updated&order=desc&per_page=50&page=1", requests);
        Assert.Contains("/search/issues?q=is:open is:pr review-requested:octocat is:public&sort=updated&order=desc&per_page=50&page=1", requests);
        Assert.Single(requests, path => path == "/repos/octocat/public");
        Assert.Null(features.Get<ITaskWriteFeature>());
        Assert.False(reader.CanArchive);
    }

    [Fact]
    public async Task ThePrivateRepositoriesGrantIncludesPrivateHitsWithoutAVisibilityLookup()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(), Search(Hit(1, "private")));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read | new ConnectedAccountAccess(PrivateRepositories));

        // Act
        var items = await reader.ListTasksAsync(Assigned, default);

        // Assert
        Assert.Equal("octocat/private", Assert.Single(items).Fields.Notes);
        Assert.Collection(api.Requests, request => Assert.Equal("/user", request.RequestUri!.AbsolutePath),
            request => Assert.DoesNotContain("is:public", Uri.UnescapeDataString(request.RequestUri!.Query)));
    }

    [Fact]
    public void AGrantWithoutTasksDoesNotBindATaskReader()
    {
        // Arrange
        using var api = new ScriptedHttpHandler();
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();

        // Act
        var features = GitHubTestServices.Bind(host.Services, access: new ConnectedAccountAccess(PrivateRepositories));

        // Assert
        Assert.Null(features.Get<ITaskReadFeature>());
        Assert.Null(features.Get<ITaskWriteFeature>());
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("https://github.com.example.test/octocat/public/issues/1")]
    [InlineData("https://github.com@evil.test/octocat/public/issues/1")]
    [InlineData("http://github.com/octocat/public/issues/1")]
    [InlineData("https://github.com:8443/octocat/public/issues/1")]
    [InlineData("https://github.com/octocat/public/issues/2")]
    [InlineData("https://github.com/octocat/other/issues/1")]
    [InlineData("https://github.com/octocat/public/issues/1?extra=1")]
    public async Task NoncanonicalLinksAreNotExposed(string link)
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(), Search(Hit(1, link: link)));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read | new ConnectedAccountAccess(PrivateRepositories));

        // Act
        var items = await reader.ListTasksAsync(Assigned, default);

        // Assert
        Assert.Null(Assert.Single(items).Link);
    }

    [Fact]
    public async Task ALongListKeepsOnlyTheFirstTwoPages()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(),
            Search(400, Enumerable.Range(1, 50).Select(id => Hit(id))),
            Search(400, Enumerable.Range(51, 50).Select(id => Hit(id))));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read | new ConnectedAccountAccess(PrivateRepositories));

        // Act
        var items = await reader.ListTasksAsync(Assigned, default);

        // Assert
        Assert.Equal(Enumerable.Range(1, 100).Select(id => $"Task {id}"), items.Select(item => item.Fields.Title));
        Assert.EndsWith("&page=2", api.Requests[^1].RequestUri!.Query);
    }

    [Fact]
    public async Task IncompleteSearchResultsFailRatherThanSavingAPartialList()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(), Json("""{"total_count":0,"incomplete_results":true,"items":[]}"""));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListTasksAsync(Assigned, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, error.Failure);
    }

    [Fact]
    public async Task AnOversizedSecondPageRestartsTheListWithSmallerPages()
    {
        // Arrange
        var oversized = Json("");
        oversized.Content.Headers.ContentLength = 4 * 1024 * 1024 + 1;
        using var api = new ScriptedHttpHandler(User(), Search(52, Hits(1, 50)), oversized,
            Search(52, Hits(1, 25)), Search(52, Hits(26, 25)), Search(52, Hits(51, 2)));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read | new ConnectedAccountAccess(PrivateRepositories));

        // Act
        var items = await reader.ListTasksAsync(Assigned, default);

        // Assert
        Assert.Equal(Enumerable.Range(1, 52).Select(id => $"Task {id}"), items.Select(item => item.Fields.Title));
        Assert.Equal(["50&page=1", "50&page=2", "25&page=1", "25&page=2", "25&page=3"],
            api.Requests.Skip(1).Select(request => request.RequestUri!.Query.Split("&per_page=")[1]));
    }

    [Fact]
    public async Task DuplicateHitsAcrossPagesFailRatherThanSavingAPartialList()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(), Search(51, Hits(1, 50)), Search(51, Hits(50, 1)));
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read | new ConnectedAccountAccess(PrivateRepositories));

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListTasksAsync(Assigned, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, error.Failure);
    }

    [Fact]
    public async Task BothFullListsCanCheckDistinctPublicRepositoriesWithoutExhaustingTheBudget()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/user")
                return User();
            if (uri.AbsolutePath.StartsWith("/repos/", StringComparison.Ordinal))
                return Json("""{"visibility":"public"}""");
            var pull = Uri.UnescapeDataString(uri.Query).Contains("review-requested:", StringComparison.Ordinal);
            var offset = uri.Query.EndsWith("&page=1", StringComparison.Ordinal) ? 0 : 50;
            var first = (pull ? 101 : 1) + offset;
            return Search(100, Enumerable.Range(first, 50).Select(id => Hit(id, $"repo-{id}", pull)));
        });
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var reader = Reader(host.Services, TasksAccountAccess.Read);

        // Act
        var lists = await ReadSnapshotAsync(reader);

        // Assert
        Assert.Equal([100, 100], lists.Select(list => list.Items.Count));
        var lookups = api.Requests.Select(request => request.RequestUri!.AbsolutePath)
            .Where(path => path.StartsWith("/repos/", StringComparison.Ordinal));
        Assert.Equal(200, lookups.Distinct(StringComparer.Ordinal).Count());
    }

    private static ITaskReadFeature Reader(IServiceProvider services, ConnectedAccountAccess access) =>
        Assert.IsAssignableFrom<ITaskReadFeature>(GitHubTestServices.Bind(services, access: access).Get<ITaskReadFeature>());

    private static async Task<List<TaskListSnapshot>> ReadSnapshotAsync(ITaskReadFeature reader)
    {
        List<TaskListSnapshot> snapshots = [];
        foreach (var list in await reader.ListListsAsync(default))
            snapshots.Add(new(list, await reader.ListTasksAsync(list.Key, default)));
        return snapshots;
    }

    private static HttpResponseMessage User() => Json("""{"login":"octocat"}""");

    private static HttpResponseMessage Search(params object[] hits) => Search(hits.Length, hits);

    private static HttpResponseMessage Search(int count, IEnumerable<object> hits) =>
        Json(JsonSerializer.Serialize(new { total_count = count, incomplete_results = false, items = hits }));

    private static IEnumerable<object> Hits(int first, int count) => Enumerable.Range(first, count).Select(id => Hit(id));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static object Hit(int id, string repo = "public", bool pull = false, string? link = null) => new
    {
        id,
        number = id,
        title = $"Task {id}",
        repository_url = $"https://api.github.com/repos/octocat/{repo}",
        html_url = link ?? $"https://github.com/octocat/{repo}/{(pull ? "pull" : "issues")}/{id}",
        updated_at = "2026-12-30T00:00:00Z",
        milestone = pull ? null : new { due_on = "2027-01-02T00:00:00Z" },
    };
}
