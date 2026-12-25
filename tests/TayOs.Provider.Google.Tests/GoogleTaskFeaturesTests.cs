using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Tasks;
using Xunit;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GoogleTaskFeaturesTests
{
    private static readonly TaskListKey List = new("alias", "list-1");
    private const string Etag = "\"etag-1\"";

    [Fact]
    public async Task ReadsEveryPageOfEveryListAndSkipsDeletedAndHiddenTasks()
    {
        var requests = new List<Uri>();
        using var reads = new StubTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("tasks.googleapis.com", request.RequestUri!.Host);
            Assert.Equal("synthetic-access", request.Headers.Authorization?.Parameter);
            requests.Add(request.RequestUri);
            return (HttpStatusCode.OK, requests.Count switch
            {
                1 => """{"items":[{"id":"list-1","title":"Mine"}],"nextPageToken":"lists2"}""",
                2 => """{"items":[{"id":"list/2","title":"Shared"}]}""",
                3 => """{"items":[{"id":"t1","etag":"\"e1\"","title":"Pay rent","notes":"Online","due":"2026-03-09T00:00:00.000Z","status":"needsAction"}],"nextPageToken":"tasks2"}""",
                4 => """
                     {"items":[{"id":"t2","etag":"\"e2\"","title":"Done","status":"completed"},
                     {"id":"t3","etag":"\"e3\"","title":"Gone","status":"needsAction","deleted":true},
                     {"id":"t4","etag":"\"e4\"","title":"Cleared","status":"completed","hidden":true}]}
                     """,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            });
        });
        using var host = Host(reads, Unexpected());
        var feature = Bind<ITaskReadFeature>(host);

        var lists = await feature.ListListsAsync(default);
        var tasks = await feature.ListTasksAsync(List, default);

        Assert.Equal([new TaskListInfo(List, "Mine"), new TaskListInfo(new("alias", "list/2"), "Shared")], lists);
        Assert.Equal("/tasks/v1/users/@me/lists", requests[0].AbsolutePath);
        Assert.Equal("lists2", QueryHelpers.ParseQuery(requests[1].Query)["pageToken"].ToString());
        Assert.Equal("/tasks/v1/lists/list-1/tasks", requests[2].AbsolutePath);
        var query = QueryHelpers.ParseQuery(requests[2].Query);
        Assert.Equal(("false", "false", "true", "true"), (query["showDeleted"].ToString(), query["showHidden"].ToString(),
            query["showCompleted"].ToString(), query["showAssigned"].ToString()));
        Assert.Equal("tasks2", QueryHelpers.ParseQuery(requests[3].Query)["pageToken"].ToString());
        Assert.Equal(
            [
                new TaskItem(new(List, "t1"), new("Pay rent", "Online", new DateDue(new(2026, 3, 9))), false, "\"e1\""),
                new TaskItem(new(List, "t2"), new("Done", null, null), true, "\"e2\"")
            ], tasks);
    }

    [Theory]
    [InlineData("2026-03-09T00:00:00.000Z", 9)]
    [InlineData("2026-03-09T23:30:00-05:00", 9)]
    public async Task MapsDueAsTheWrittenDate(string due, int day)
    {
        var item = Assert.Single(await ReadTasksAsync($$"""{"items":[{"id":"t","etag":"e","title":"x","status":"needsAction","due":"{{due}}"}]}"""));

        Assert.True(item.Fields.Due is DateDue date && date.Date == new DateOnly(2026, 3, day));
    }

    [Theory]
    [InlineData("""{"items":[{"id":"t","etag":"e","title":"x","status":"needsAction","due":"09/03/2026"}]}""")]
    [InlineData("""{"items":[{"id":"t","etag":"e","title":"x","status":"unknown"}]}""")]
    [InlineData("""{"items":[{"id":"t","title":"x","status":"needsAction"}]}""")]
    [InlineData("""{"items":null}""")]
    public async Task RejectsMalformedTasks(string json) =>
        await Assert.ThrowsAnyAsync<JsonException>(() => ReadTasksAsync(json));

    [Fact]
    public async Task RejectsRepeatedPageTokens() =>
        await Assert.ThrowsAnyAsync<JsonException>(() => ReadTasksAsync("""{"items":[],"nextPageToken":"same"}"""));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"insufficientPermissions"}]}}""", AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"rateLimitExceeded"}]}}""", AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.NotFound, "{}", AccountProviderFailure.Transient)]
    public async Task MapsReadFailures(HttpStatusCode status, string body, AccountProviderFailure failure)
    {
        using var reads = new StubTransport(_ => (status, body));
        using var host = Host(reads, Unexpected());

        var error = await Assert.ThrowsAsync<AccountProviderException>(() => Bind<ITaskReadFeature>(host).ListListsAsync(default));
        Assert.Equal(failure, error.Failure);
    }

    [Fact]
    public async Task AGrantFromAnEarlierAppRegistrationMustReconnect()
    {
        using var host = Host(Unexpected(), Unexpected());

        var read = await Assert.ThrowsAsync<AccountProviderException>(() =>
            Bind<ITaskReadFeature>(host, isCurrentClient: false).ListListsAsync(default));
        var write = await Assert.ThrowsAsync<AccountProviderException>(() =>
            Bind<ITaskWriteFeature>(host, isCurrentClient: false).PrepareAsync(default));
        Assert.Equal((AccountProviderFailure.ReconnectRequired, AccountProviderFailure.ReconnectRequired), (read.Failure, write.Failure));
    }

    [Fact]
    public async Task CreatesATaskWithADateOnlyDueDate()
    {
        HttpRequestMessage? sent = null;
        string? body = null;
        using var writes = new StubTransport(async (request, _) =>
        {
            (sent, body) = (request, await request.Content!.ReadAsStringAsync());
            return Response(HttpStatusCode.OK,
                """{"id":"new","etag":"\"n1\"","title":"Call","due":"2026-04-01T00:00:00.000Z","status":"needsAction"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.CreateAsync(List, new("Call", null, new DateDue(new(2026, 4, 1))), default);

        Assert.Equal((HttpMethod.Post, "/tasks/v1/lists/list-1/tasks"), (sent!.Method, sent.RequestUri!.AbsolutePath));
        Assert.False(sent.Headers.Contains("If-Match"));
        Assert.Equal("""{"title":"Call","due":"2026-04-01T00:00:00.000Z"}""", body);
        Assert.True(result is TaskItem item && item == new TaskItem(new(List, "new"), new("Call", null, new DateDue(new(2026, 4, 1))), false, "\"n1\""));
    }

    [Theory]
    [InlineData("Renamed", "Notes", """{"title":"Renamed"}""")]
    [InlineData("Title", null, """{"notes":null}""")]
    public async Task EditsOnlyChangedFieldsWithTheEtagAsAPrecondition(string title, string? notes, string expected)
    {
        HttpRequestMessage? sent = null;
        string? body = null;
        using var writes = new StubTransport(async (request, _) =>
        {
            (sent, body) = (request, await request.Content!.ReadAsStringAsync());
            return Response(HttpStatusCode.OK, $$"""{"id":"t","etag":"\"e2\"","title":"{{title}}","status":"needsAction","due":"2026-03-09T00:00:00.000Z"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.EditAsync(Current(), new(title, notes, new DateDue(new(2026, 3, 9))), default);

        Assert.Equal((HttpMethod.Patch, "/tasks/v1/lists/list-1/tasks/t"), (sent!.Method, sent.RequestUri!.AbsolutePath));
        Assert.Equal(Etag, Assert.Single(sent.Headers.GetValues("If-Match")));
        // Parent, links, assignment, deadline and position are never sent, so Google keeps them.
        Assert.Equal(expected, body);
        Assert.True(result is TaskItem item && item.Version == "\"e2\"");
    }

    [Fact]
    public async Task ClearsTheDueDateAndSkipsAnUnchangedEdit()
    {
        var bodies = new List<string>();
        using var writes = new StubTransport(async (request, _) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return Response(HttpStatusCode.OK, """{"id":"t","etag":"\"e2\"","title":"Title","notes":"Notes","status":"needsAction"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var unchanged = await write.EditAsync(Current(), Current().Fields, default);
        await write.EditAsync(Current(), Current().Fields with { Due = null }, default);

        Assert.True(unchanged is TaskItem item && item == Current());
        Assert.Equal(["""{"due":null}"""], bodies);
    }

    [Theory]
    [InlineData(false, true, """{"status":"completed"}""")]
    [InlineData(true, false, """{"status":"needsAction","completed":null}""")]
    public async Task CompletesAndReopens(bool wasCompleted, bool completed, string expected)
    {
        string? body = null;
        using var writes = new StubTransport(async (request, _) =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Response(HttpStatusCode.OK, $$"""{"id":"t","etag":"\"e2\"","title":"Title","status":"{{(completed ? "completed" : "needsAction")}}"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.SetCompletedAsync(Current() with { IsCompleted = wasCompleted }, completed, default);

        Assert.Equal(expected, body);
        Assert.True(result is TaskItem item && item.IsCompleted == completed);
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task AStaleEtagReturnsTheCurrentTaskAsAConflict(HttpStatusCode status)
    {
        var requests = new List<HttpMethod>();
        using var writes = new StubTransport(request =>
        {
            requests.Add(request.Method);
            return request.Method == HttpMethod.Get
                ? (HttpStatusCode.OK, """{"id":"t","etag":"\"e9\"","title":"Changed elsewhere","status":"needsAction"}""")
                : (status, """{"error":{"code":412}}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.EditAsync(Current(), Current().Fields with { Title = "Mine" }, default);

        Assert.Equal([HttpMethod.Patch, HttpMethod.Get], requests);
        Assert.True(result is TaskConflict conflict && conflict.Current ==
            new TaskItem(new(List, "t"), new("Changed elsewhere", null, null), false, "\"e9\""));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task AConflictWhoseReReadIsRejectedLosesAccess(HttpStatusCode status, bool reconnect)
    {
        using var writes = new StubTransport(request => request.Method == HttpMethod.Get
            ? (status, """{"error":{"errors":[{"reason":"authError"}]}}""")
            : (HttpStatusCode.PreconditionFailed, "{}"));
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.SetCompletedAsync(Current(), true, default);

        Assert.True(result is TaskAccessLost lost && lost.Reconnect == reconnect);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task ARevokedOrMissingGrantLosesAccessWithoutRetrying(HttpStatusCode status, bool reconnect)
    {
        var count = 0;
        using var writes = new StubTransport(_ =>
        {
            count++;
            return (status, """{"error":{"errors":[{"reason":"authError"}]}}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        var result = await write.SetCompletedAsync(Current(), true, default);

        Assert.Equal(1, count);
        Assert.True(result is TaskAccessLost lost && lost.Reconnect == reconnect);
    }

    [Fact]
    public async Task AServerFailureIsNotConfirmedOrRetried()
    {
        var count = 0;
        using var writes = new StubTransport(_ =>
        {
            count++;
            return (HttpStatusCode.InternalServerError, "{}");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        await Assert.ThrowsAsync<AccountProviderException>(() => write.CreateAsync(List, new("x", null, null), default));
        Assert.Equal(1, count);
    }

    private static TaskItem Current() =>
        new(new(List, "t"), new("Title", "Notes", new DateDue(new(2026, 3, 9))), false, Etag);

    private static async Task<IReadOnlyList<TaskItem>> ReadTasksAsync(string json)
    {
        using var reads = new StubTransport(_ => (HttpStatusCode.OK, json));
        using var host = Host(reads, Unexpected());
        return await Bind<ITaskReadFeature>(host).ListTasksAsync(List, default);
    }

    private static Microsoft.Extensions.Hosting.IHost Host(HttpMessageHandler reads, HttpMessageHandler writes)
    {
        var builder = GoogleTestServices.CreateBuilder();
        builder.Services.AddHttpClient("GoogleTasksProvider").ConfigurePrimaryHttpMessageHandler(() => reads);
        builder.Services.AddHttpClient("GoogleTasksChanges").ConfigurePrimaryHttpMessageHandler(() => writes);
        return builder.Build();
    }

    private static TFeature Bind<TFeature>(Microsoft.Extensions.Hosting.IHost host, bool isCurrentClient = true) where TFeature : class =>
        GoogleTestServices.Bind<TFeature>(host.Services, new HttpClient(Unexpected()), "synthetic-access", isCurrentClient);

    private static StubTransport Unexpected() => new(_ => throw new InvalidOperationException("Unexpected HTTP request."));

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public StubTransport(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : this((request, _) =>
        {
            var (status, body) = respond(request);
            return Task.FromResult(Response(status, body));
        })
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
