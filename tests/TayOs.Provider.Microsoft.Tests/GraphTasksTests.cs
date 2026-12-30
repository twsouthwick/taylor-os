using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tasks;
using Xunit;

namespace TayOs.Provider.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphTasksTests
{
    private const string ListsPath = "/v1.0/me/todo/lists";
    private const string TasksPath = ListsPath + "/work%3D/tasks";
    private const string Tag = "W/\"old\"";
    private static readonly TaskListKey List = new("alias", "work=");
    private static readonly TaskItem Current = new(new(List, "task-1"),
        new("Current", "Existing notes", new TaskDue(new TimedDue(new(2026, 8, 2, 14, 30, 0, TimeSpan.FromHours(-4))))),
        false, Tag);

    [Theory]
    [InlineData("2026-08-02T00:00:00.0000000")]
    [InlineData("2026-08-02T04:00:00Z")]
    public async Task ReadsAllPagesAndKeepsDateOnlyAndTimedDueValuesDistinct(string midnight)
    {
        using var graph = new FakeGraph(
            _ => Json(Page("""{"id":"work=","displayName":"Work"}""", $"https://graph.microsoft.com{ListsPath}?$skiptoken=lists")),
            _ => Json(Page("""{"id":"personal","displayName":"Personal"}""")),
            _ => Json(Page($$$"""
                {"id":"task-1","@odata.etag":"W/\"old\"","title":"Planner-free","status":"notStarted",
                 "body":{"contentType":"html","content":"<h1>Shopping</h1><p>First &amp; second<br><strong>next</strong></p><script>not notes</script>"},
                 "dueDateTime":{"dateTime":"{{{midnight}}}","timeZone":"Eastern Standard Time"}}
                """, $"https://graph.microsoft.com{ListsPath}('work=')/tasks?$skiptoken=tasks")),
            _ => Json(Page("""
                {"id":"task-2","@odata.etag":"W/\"new\"","title":"Timed","status":"completed",
                 "body":{"contentType":"text","content":"Keep <literal>"},
                 "dueDateTime":{"dateTime":"2026-08-02T14:30:00","timeZone":"America/New_York"}}
                """)));

        var lists = await graph.Reader.ListListsAsync(default);
        Assert.Equal([new TaskListInfo(List, "Work"), new(new("alias", "personal"), "Personal")], lists);
        Assert.Collection(await graph.Reader.ListTasksAsync(List, default),
            task =>
            {
                Assert.Equal(new TaskKey(List, "task-1"), task.Key);
                Assert.Equal("Shopping\nFirst & second\nnext", task.Fields.Notes);
                Assert.True(task.Fields.Due is { } due && due is DateDue { Date: var date } && date == new DateOnly(2026, 8, 2));
                Assert.False(task.IsCompleted);
                Assert.Equal(Tag, task.Version);
            },
            task =>
            {
                Assert.Equal(new TaskKey(List, "task-2"), task.Key);
                Assert.Equal("Keep <literal>", task.Fields.Notes);
                Assert.True(task.Fields.Due is { } due && due is TimedDue { At: var at } &&
                    at.EqualsExact(new DateTimeOffset(2026, 8, 2, 14, 30, 0, TimeSpan.FromHours(-4))));
                Assert.True(task.IsCompleted);
            });
        Assert.Equal([ListsPath, $"{ListsPath}?$skiptoken=lists", TasksPath, $"{ListsPath}('work=')/tasks?$skiptoken=tasks"],
            graph.Calls.Select(call => call.Uri.PathAndQuery));
        Assert.All(graph.Calls, call => Assert.Equal(HttpMethod.Get, call.Method));
    }

    [Theory]
    [InlineData("https://different.example/v1.0/me/todo/lists")]
    [InlineData("https://graph.microsoft.com/v1.0/me/todo/lists/another/tasks")]
    [InlineData("https://graph.microsoft.com/v1.0/me/todo/lists")]
    public async Task InvalidOrRepeatedNextLinkFailsInsteadOfReturningPartialData(string next)
    {
        using var graph = new FakeGraph(_ => Json(Page("""{"id":"work","displayName":"Work"}""", next)));

        await Assert.ThrowsAnyAsync<Exception>(() => graph.Reader.ListListsAsync(default));
        Assert.Single(graph.Calls);
    }

    [Fact]
    public async Task EditAndCompletionPatchOnlyChangedFieldsAndUseTheTaskETag()
    {
        using var graph = new FakeGraph(
            _ => Json(TaskJson("task-1", "Updated")),
            _ => Json(TaskJson("task-1", "Updated", completed: true)),
            _ => Json(TaskJson("task-1", "Updated")));
        var write = await graph.Writer.PrepareAsync(default);

        var edit = await write.EditAsync(Current, Current.Fields with { Title = "Updated" }, default);
        Assert.True(edit is TaskItem { Fields.Title: "Updated", Version: "W/\"new\"" });
        var done = await write.SetCompletedAsync(Current, true, default);
        Assert.True(done is TaskItem { IsCompleted: true });
        var reopened = await write.SetCompletedAsync(Current, false, default);
        Assert.True(reopened is TaskItem { IsCompleted: false });

        Assert.All(graph.Calls, call =>
        {
            Assert.Equal(HttpMethod.Patch, call.Method);
            Assert.Equal(TasksPath + "/task-1", call.Uri.AbsolutePath);
            Assert.Equal(Tag, call.IfMatch);
        });
        Assert.Collection(graph.Calls,
            call => AssertField(call, "title", "Updated"),
            call => AssertField(call, "status", "completed"),
            call => AssertField(call, "status", "notStarted"));
    }

    [Fact]
    public async Task CreateEncodesNotesAndCalendarDateAndEditCanClearBoth()
    {
        using var graph = new FakeGraph(
            _ => Json(TaskJson("task-2", "New task"), HttpStatusCode.Created),
            _ => Json(TaskJson("task-1", "Current")));
        var write = await graph.Writer.PrepareAsync(default);
        var date = new TaskDue(new DateDue(new(2026, 8, 2)));

        var created = await write.CreateAsync(List, new("New task", "<b>literal</b>\nnext", date), default);
        Assert.True(created is TaskItem { Key.TaskId: "task-2" });
        Assert.True(await write.EditAsync(Current, Current.Fields with { Notes = null, Due = null }, default) is TaskItem);

        Assert.Collection(graph.Calls,
            call =>
            {
                Assert.Equal(HttpMethod.Post, call.Method);
                Assert.Equal(TasksPath, call.Uri.AbsolutePath);
                Assert.Null(call.IfMatch);
                using var request = JsonDocument.Parse(call.Body!);
                Assert.Equal(["title", "body", "dueDateTime"], request.RootElement.EnumerateObject().Select(field => field.Name));
                Assert.Equal("New task", request.RootElement.GetProperty("title").GetString());
                Assert.Equal("html", request.RootElement.GetProperty("body").GetProperty("contentType").GetString());
                Assert.Equal("&lt;b&gt;literal&lt;/b&gt;<br>next", request.RootElement.GetProperty("body").GetProperty("content").GetString());
                Assert.Equal("2026-08-02T00:00:00", request.RootElement.GetProperty("dueDateTime").GetProperty("dateTime").GetString());
                Assert.Equal("UTC", request.RootElement.GetProperty("dueDateTime").GetProperty("timeZone").GetString());
            },
            call =>
            {
                using var request = JsonDocument.Parse(call.Body!);
                Assert.Equal(["body", "dueDateTime"], request.RootElement.EnumerateObject().Select(field => field.Name));
                Assert.Equal("", request.RootElement.GetProperty("body").GetProperty("content").GetString());
                Assert.Equal(JsonValueKind.Null, request.RootElement.GetProperty("dueDateTime").ValueKind);
            });
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ConflictsAndLostAccessAreNotRetried(HttpStatusCode status)
    {
        using var graph = new FakeGraph(_ => Json("""{"error":{"code":"synthetic"}}""", status));
        var write = await graph.Writer.PrepareAsync(default);

        var result = await write.SetCompletedAsync(Current, true, default);
        Assert.True(status switch
        {
            HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed =>
                result is TaskConflict { Current: var stale } && stale.Key == Current.Key,
            HttpStatusCode.Unauthorized => result is TaskAccessLost { Reconnect: true },
            HttpStatusCode.Forbidden => result is TaskAccessLost { Reconnect: false },
            _ => false
        });
        Assert.Single(graph.Calls);
        Assert.Equal(1, graph.TokenReads);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RevokedReadFailsEvenAfterAnEarlierPage(HttpStatusCode status)
    {
        using var graph = new FakeGraph(
            _ => Json(Page("""{"id":"work","displayName":"Work"}""", $"https://graph.microsoft.com{ListsPath}?$skiptoken=next")),
            _ => Json("{}", status));

        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => graph.Reader.ListListsAsync(default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, failure.Failure);
        Assert.Equal(2, graph.Calls.Count);
    }

    [Fact]
    public async Task ACancelledOrUnfencedPatchDoesNotSend()
    {
        using var graph = new FakeGraph();
        var write = await graph.Writer.PrepareAsync(default);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.SetCompletedAsync(Current, true, cancelled.Token));
        await Assert.ThrowsAnyAsync<Exception>(() => write.SetCompletedAsync(Current with { Version = "*" }, true, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.CreateAsync(List with { AccountAlias = "other" }, Current.Fields with { Due = null }, default));
        Assert.Empty(graph.Calls);
    }

    [Theory]
    [InlineData(true, null, false, false)]
    [InlineData(true, TasksAccountAccess.ReadId, true, false)]
    [InlineData(true, TasksAccountAccess.WriteId, true, true)]
    [InlineData(false, TasksAccountAccess.WriteId, false, false)]
    public void BindsOnlyTheFeaturesCoveredByTheMicrosoftRowAndGrant(bool microsoft, string? id, bool read, bool write)
    {
        using var graph = new FakeGraph();
        var features = graph.Bind(microsoft, id is null ? default : new(id));

        Assert.Equal(read, features.Get<ITaskReadFeature>() is not null);
        Assert.Equal(write, features.Get<ITaskWriteFeature>() is not null);
        Assert.Empty(graph.Calls);
    }

    private static string Page(string items, string? next = null) => next is null ? $$"""{"value":[{{items}}]}"""
        : $$"""{"value":[{{items}}],"@odata.nextLink":{{JsonSerializer.Serialize(next)}}}""";

    private static string TaskJson(string id, string title, bool completed = false) =>
        $$"""{"id":"{{id}}","@odata.etag":"W/\"new\"","title":"{{title}}","status":"{{(completed ? "completed" : "notStarted")}}"}""";

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void AssertField(Call call, string name, string value)
    {
        using var request = JsonDocument.Parse(call.Body!);
        var field = Assert.Single(request.RootElement.EnumerateObject());
        Assert.Equal(name, field.Name);
        Assert.Equal(value, field.Value.GetString());
    }

    private sealed record Call(HttpMethod Method, Uri Uri, string? IfMatch, string? Body);

    private sealed class FakeGraph : HttpMessageHandler
    {
        private readonly ServiceProvider services;
        private readonly HttpClient unused = MicrosoftTestServices.UnusedAccountClient("To Do");
        private readonly Queue<Func<Call, HttpResponseMessage>> responses;

        public FakeGraph(params Func<Call, HttpResponseMessage>[] responses)
        {
            this.responses = new(responses);
            var builder = MicrosoftTestServices.CreateBuilder();
            builder.Services.AddHttpClient("GraphTasks").ConfigurePrimaryHttpMessageHandler(() => this);
            services = builder.Services.BuildServiceProvider();
            var features = Bind(true, TasksAccountAccess.Write);
            Reader = Assert.IsAssignableFrom<ITaskReadFeature>(features.Get<ITaskReadFeature>());
            Writer = Assert.IsAssignableFrom<ITaskWriteFeature>(features.Get<ITaskWriteFeature>());
        }

        public ITaskReadFeature Reader { get; }
        public ITaskWriteFeature Writer { get; }
        public List<Call> Calls { get; } = [];
        public int TokenReads { get; private set; }

        public IFeatureCollection Bind(bool microsoft, ConnectedAccountAccess access)
        {
            if (access.Contains(TasksAccountAccess.WriteId))
                access |= TasksAccountAccess.Read;
            var scopes = services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value.Requests
                .Where(request => request.Provider == ConnectedAccountProviders.Graph && access.Contains(request.Access))
                .SelectMany(request => request.Features).ToHashSet();
            return MicrosoftTestServices.Features(services, unused, new MicrosoftTestServices.TestTokens(() =>
            {
                TokenReads++;
                return "synthetic-token";
            }), allows: scopes.Contains, matchingProvider: microsoft);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer synthetic-token", request.Headers.Authorization?.ToString());
            var call = new Call(request.Method, Assert.IsType<Uri>(request.RequestUri),
                request.Headers.IfMatch.SingleOrDefault()?.ToString(),
                request.Content is { } content ? await content.ReadAsStringAsync(cancellationToken) : null);
            Calls.Add(call);
            Assert.True(responses.TryDequeue(out var response), "Unexpected Graph request.");
            return response(call);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                services.Dispose();
                unused.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
