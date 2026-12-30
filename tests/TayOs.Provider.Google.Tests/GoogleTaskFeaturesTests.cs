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
    public async Task ReadsEveryPageOfEveryTaskListWithGetRequestsOnly()
    {
        // Arrange
        var requests = new List<Uri>();
        var sent = new List<(HttpMethod Method, string Host, string? Token)>();
        using var reads = new StubTransport(request =>
        {
            sent.Add((request.Method, request.RequestUri!.Host, request.Headers.Authorization?.Parameter));
            requests.Add(request.RequestUri);
            return (HttpStatusCode.OK, requests.Count switch
            {
                1 => """{"items":[{"id":"list-1","title":"Mine"}],"nextPageToken":"lists2"}""",
                2 => """{"items":[{"id":"list/2","title":"Shared"}]}""",
                _ => throw new InvalidOperationException("Unexpected provider request.")
            });
        });
        using var host = Host(reads, Unexpected());
        var feature = Bind<ITaskReadFeature>(host);

        // Act
        var lists = await feature.ListListsAsync(default);

        // Assert
        Assert.Equal([new TaskListInfo(List, "Mine"), new TaskListInfo(new("alias", "list/2"), "Shared")], lists);
        Assert.All(sent, request => Assert.Equal((HttpMethod.Get, "tasks.googleapis.com", "synthetic-access"), request));
        Assert.Equal("/tasks/v1/users/@me/lists", requests[0].AbsolutePath);
        Assert.Equal("lists2", QueryHelpers.ParseQuery(requests[1].Query)["pageToken"].ToString());
    }

    [Fact]
    public async Task ReadsEveryPageOfAListAndSkipsDeletedAndHiddenTasks()
    {
        // Arrange
        var requests = new List<Uri>();
        var sent = new List<(HttpMethod Method, string Host, string? Token)>();
        using var reads = new StubTransport(request =>
        {
            sent.Add((request.Method, request.RequestUri!.Host, request.Headers.Authorization?.Parameter));
            requests.Add(request.RequestUri);
            return (HttpStatusCode.OK, requests.Count switch
            {
                1 => """{"items":[{"id":"t1","etag":"\"e1\"","title":"Pay rent","notes":"Online","due":"2026-03-09T00:00:00.000Z","status":"needsAction"}],"nextPageToken":"tasks2"}""",
                2 => """
                     {"items":[{"id":"t2","etag":"\"e2\"","title":"Done","status":"completed"},
                     {"id":"t3","etag":"\"e3\"","title":"Gone","status":"needsAction","deleted":true},
                     {"id":"t4","etag":"\"e4\"","title":"Cleared","status":"completed","hidden":true}]}
                     """,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            });
        });
        using var host = Host(reads, Unexpected());
        var feature = Bind<ITaskReadFeature>(host);

        // Act
        var tasks = await feature.ListTasksAsync(List, default);

        // Assert
        Assert.All(sent, request => Assert.Equal((HttpMethod.Get, "tasks.googleapis.com", "synthetic-access"), request));
        Assert.Equal("/tasks/v1/lists/list-1/tasks", requests[0].AbsolutePath);
        var query = QueryHelpers.ParseQuery(requests[0].Query);
        Assert.Equal(("false", "false", "true", "true"), (query["showDeleted"].ToString(), query["showHidden"].ToString(),
            query["showCompleted"].ToString(), query["showAssigned"].ToString()));
        Assert.Equal("tasks2", QueryHelpers.ParseQuery(requests[1].Query)["pageToken"].ToString());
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
        // Arrange
        var json = $$"""{"items":[{"id":"t","etag":"e","title":"x","status":"needsAction","due":"{{due}}"}]}""";

        // Act
        var tasks = await ReadTasksAsync(json);

        // Assert
        var item = Assert.Single(tasks);
        Assert.True(item.Fields.Due is DateDue date && date.Date == new DateOnly(2026, 3, day));
    }

    [Theory]
    [InlineData("""{"items":[{"id":"t","etag":"e","title":"x","status":"needsAction","due":"09/03/2026"}]}""")]
    [InlineData("""{"items":[{"id":"t","etag":"e","title":"x","status":"unknown"}]}""")]
    [InlineData("""{"items":[{"id":"t","title":"x","status":"needsAction"}]}""")]
    [InlineData("""{"items":null}""")]
    public async Task RejectsMalformedTasks(string json)
    {
        // Arrange
        var read = () => ReadTasksAsync(json);

        // Act & Assert
        await Assert.ThrowsAnyAsync<JsonException>(read);
    }

    [Fact]
    public async Task RejectsRepeatedPageTokens()
    {
        // Arrange
        var read = () => ReadTasksAsync("""{"items":[],"nextPageToken":"same"}""");

        // Act & Assert
        await Assert.ThrowsAnyAsync<JsonException>(read);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"insufficientPermissions"}]}}""", AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"rateLimitExceeded"}]}}""", AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.NotFound, "{}", AccountProviderFailure.Transient)]
    public async Task MapsReadFailures(HttpStatusCode status, string body, AccountProviderFailure failure)
    {
        // Arrange
        using var reads = new StubTransport(_ => (status, body));
        using var host = Host(reads, Unexpected());
        var feature = Bind<ITaskReadFeature>(host);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ListListsAsync(default));

        // Assert
        Assert.Equal(failure, error.Failure);
    }

    [Fact]
    public async Task AReadGrantFromAnEarlierAppRegistrationMustReconnect()
    {
        // Arrange
        using var host = Host(Unexpected(), Unexpected());
        var feature = Bind<ITaskReadFeature>(host, isCurrentClient: false);

        // Act
        var read = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, read.Failure);
    }

    [Fact]
    public async Task AWriteGrantFromAnEarlierAppRegistrationMustReconnect()
    {
        // Arrange
        using var host = Host(Unexpected(), Unexpected());
        var feature = Bind<ITaskWriteFeature>(host, isCurrentClient: false);

        // Act
        var write = await Assert.ThrowsAsync<AccountProviderException>(() => feature.PrepareAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, write.Failure);
    }

    [Fact]
    public async Task CreatesATaskWithADateOnlyDueDate()
    {
        // Arrange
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

        // Act
        var result = await write.CreateAsync(List, new("Call", null, new DateDue(new(2026, 4, 1))), default);

        // Assert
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
        // Arrange
        HttpRequestMessage? sent = null;
        string? body = null;
        using var writes = new StubTransport(async (request, _) =>
        {
            (sent, body) = (request, await request.Content!.ReadAsStringAsync());
            return Response(HttpStatusCode.OK, $$"""{"id":"t","etag":"\"e2\"","title":"{{title}}","status":"needsAction","due":"2026-03-09T00:00:00.000Z"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var result = await write.EditAsync(Current(), new(title, notes, new DateDue(new(2026, 3, 9))), default);

        // Assert
        Assert.Equal((HttpMethod.Patch, "/tasks/v1/lists/list-1/tasks/t"), (sent!.Method, sent.RequestUri!.AbsolutePath));
        Assert.Equal(Etag, Assert.Single(sent.Headers.GetValues("If-Match")));
        // Parent, links, assignment, deadline and position are never sent, so Google keeps them.
        Assert.Equal(expected, body);
        Assert.True(result is TaskItem item && item.Version == "\"e2\"");
    }

    [Fact]
    public async Task AnUnchangedEditSendsNothingAndKeepsTheCurrentTask()
    {
        // Arrange
        var bodies = new List<string>();
        using var writes = RecordingWrites(bodies);
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var unchanged = await write.EditAsync(Current(), Current().Fields, default);

        // Assert
        Assert.True(unchanged is TaskItem item && item == Current());
        Assert.Empty(bodies);
    }

    [Fact]
    public async Task ClearsTheDueDate()
    {
        // Arrange
        var bodies = new List<string>();
        using var writes = RecordingWrites(bodies);
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        await write.EditAsync(Current(), Current().Fields with { Due = null }, default);

        // Assert
        Assert.Equal(["""{"due":null}"""], bodies);
    }

    [Theory]
    [InlineData(false, true, """{"status":"completed"}""")]
    [InlineData(true, false, """{"status":"needsAction","completed":null}""")]
    public async Task CompletesAndReopens(bool wasCompleted, bool completed, string expected)
    {
        // Arrange
        string? body = null;
        using var writes = new StubTransport(async (request, _) =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Response(HttpStatusCode.OK, $$"""{"id":"t","etag":"\"e2\"","title":"Title","status":"{{(completed ? "completed" : "needsAction")}}"}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var result = await write.SetCompletedAsync(Current() with { IsCompleted = wasCompleted }, completed, default);

        // Assert
        Assert.Equal(expected, body);
        Assert.True(result is TaskItem item && item.IsCompleted == completed);
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task AStaleEtagReturnsTheCurrentTaskAsAConflict(HttpStatusCode status)
    {
        // Arrange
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

        // Act
        var result = await write.EditAsync(Current(), Current().Fields with { Title = "Mine" }, default);

        // Assert
        Assert.Equal([HttpMethod.Patch, HttpMethod.Get], requests);
        Assert.True(result is TaskConflict conflict && conflict.Current ==
            new TaskItem(new(List, "t"), new("Changed elsewhere", null, null), false, "\"e9\""));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task AConflictWhoseReReadIsRejectedLosesAccess(HttpStatusCode status, bool reconnect)
    {
        // Arrange
        using var writes = new StubTransport(request => request.Method == HttpMethod.Get
            ? (status, """{"error":{"errors":[{"reason":"authError"}]}}""")
            : (HttpStatusCode.PreconditionFailed, "{}"));
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var result = await write.SetCompletedAsync(Current(), true, default);

        // Assert
        Assert.True(result is TaskAccessLost lost && lost.Reconnect == reconnect);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task ARevokedOrMissingGrantLosesAccessWithoutRetrying(HttpStatusCode status, bool reconnect)
    {
        // Arrange
        var count = 0;
        using var writes = new StubTransport(_ =>
        {
            count++;
            return (status, """{"error":{"errors":[{"reason":"authError"}]}}""");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var result = await write.SetCompletedAsync(Current(), true, default);

        // Assert
        Assert.Equal(1, count);
        Assert.True(result is TaskAccessLost lost && lost.Reconnect == reconnect);
    }

    [Fact]
    public async Task AServerFailureIsNotConfirmedOrRetried()
    {
        // Arrange
        var count = 0;
        using var writes = new StubTransport(_ =>
        {
            count++;
            return (HttpStatusCode.InternalServerError, "{}");
        });
        using var host = Host(Unexpected(), writes);
        var write = await Bind<ITaskWriteFeature>(host).PrepareAsync(default);

        // Act
        var error = await Record.ExceptionAsync(() => write.CreateAsync(List, new("x", null, null), default));

        // Assert
        Assert.IsType<AccountProviderException>(error);
        Assert.Equal(1, count);
    }

    private static StubTransport RecordingWrites(List<string> bodies) => new(async (request, _) =>
    {
        bodies.Add(await request.Content!.ReadAsStringAsync());
        return Response(HttpStatusCode.OK, """{"id":"t","etag":"\"e2\"","title":"Title","notes":"Notes","status":"needsAction"}""");
    });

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
