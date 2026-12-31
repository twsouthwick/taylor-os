using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Home;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.HomeAssistant.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAssistantTaskReaderTests
{
    private const string ProviderId = "homeassistant";
    private const string Server = "https://assistant.example.test/house/";
    private const string GetItems = "/house/api/services/todo/get_items?return_response";
    private const int MaxLists = 50;
    private const string ShoppingState = """{"entity_id":"todo.shopping","state":"2","attributes":{"friendly_name":"Shopping list"}}""";

    [Fact]
    public async Task ATaskReadFindsListsInTheRegistryAndAsksForTheirItemsByID()
    {
        // Arrange
        await using var host = CreateHost();
        var socket = new FakeRegistry("todo.shopping");
        var fake = new FakeServer
        {
            ["/house/api/states/todo.shopping"] = ShoppingState,
            [GetItems] = """
                {"changed_states":[],"service_response":{
                  "todo.shopping":{"items":[
                    {"summary":"Milk","uid":"a1","status":"needs_action","due":"2026-12-04"},
                    {"summary":"Pick up parcel","uid":"a2","status":"completed","due":"2026-12-05T17:00:00+00:00","description":"Line one\nLine two\u0000"},
                    {"uid":"a3","status":"needs_action"}]}}}
                """
        };
        var account = await BindAsync(host, fake, socket);
        var reader = account.Features.Get<ITaskReadFeature>()!;
        var list = Assert.Single(await reader.ListListsAsync(default));

        // Act
        var items = await reader.ListTasksAsync(list.Key, default);

        // Assert
        Assert.Equal("Shopping list", list.Name);
        Assert.Equal(account.Alias, list.Key.AccountAlias);
        Assert.Collection(items,
            milk =>
            {
                Assert.Equal(new TaskDraft("Milk", null, new TaskDue(new DateDue(new DateOnly(2026, 12, 4)))), milk.Fields);
                Assert.False(milk.IsCompleted);
            },
            parcel =>
            {
                Assert.Equal(new TaskDraft("Pick up parcel", "Line one\nLine two",
                    new TaskDue(new TimedDue(new DateTimeOffset(2026, 12, 5, 17, 0, 0, TimeSpan.Zero)))), parcel.Fields);
                Assert.True(parcel.IsCompleted);
            },
            untitled => Assert.Equal("Untitled task", untitled.Fields.Title));
        Assert.Equal(["api/websocket"], socket.Opened);
        Assert.Equal("""{"type":"auth"}|access_token""", socket.Sent[0]);
        Assert.Equal("""{"id":1,"type":"config/entity_registry/list_for_display","include":{"domains":["todo"]}}""", socket.Sent[1]);
        Assert.Equal(["/house/api/states/todo.shopping", GetItems], fake.Requests.Select(request => request.Path));
        Assert.Equal("""{"entity_id":["todo.shopping"]}""", fake.Requests[^1].Body);
    }

    [Fact]
    public async Task EntriesThatAreNotToDoListsAreDroppedButCountTowardTheLimit()
    {
        // Arrange
        await using var host = CreateHost();
        var entities = Enumerable.Range(0, MaxLists).Select(index => $"light.l{index}").Append("todo.shopping").ToArray();
        var fake = new FakeServer();
        var reader = (await BindAsync(host, fake, new FakeRegistry(entities))).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task AnEmptyRegistryShowsNoneFoundWithoutReadingStatesOrItems()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var reader = (await BindAsync(host, fake, new FakeRegistry())).Features.Get<ITaskReadFeature>()!;

        // Act
        var lists = await reader.ListListsAsync(default);

        // Assert
        Assert.Empty(lists);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("unknown")]
    public async Task AnOfflineToDoListFailsTheReadAsTransientWithoutAskingForItems(string state)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            ["/house/api/states/todo.shopping"] = ShoppingState,
            ["/house/api/states/todo.chores"] = """{"entity_id":"todo.chores","state":"STATE","attributes":{}}"""
                .Replace("STATE", state, StringComparison.Ordinal)
        };
        var reader = (await BindAsync(host, fake, new FakeRegistry("todo.shopping", "todo.chores"))).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
        Assert.Null(ex.Detail);
        Assert.DoesNotContain(fake.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task RegisteredListsWhoseIntegrationIsNotLoadedFailAsTransientAndNameTheStoredList()
    {
        // Arrange
        await using var host = CreateHost();
        var socket = new FakeRegistry("todo.shopping");
        var fake = new FakeServer
        {
            ["/house/api/states/todo.shopping"] = ShoppingState,
            [GetItems] = """{"service_response":{"todo.shopping":{"items":[{"summary":"Milk","uid":"a1"}]}}}"""
        };
        var reader = (await BindAsync(host, fake, socket)).Features.Get<ITaskReadFeature>()!;
        var stored = Assert.Single(await reader.ListListsAsync(default));
        // The integration stops loading: its entities have no state and the service no longer exists.
        fake.Remove("/house/api/states/todo.shopping");
        fake.Remove(GetItems);
        fake.Requests.Clear();

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
        Assert.Equal(stored.Key.ListId, ex.Detail?.SourceId);
        Assert.Equal(nameof(AccountProviderFailure.Transient), ex.Message);
        Assert.Equal(["/house/api/states/todo.shopping"], fake.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task AToDoListMissingFromTheServiceResponseFailsTheRead()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            ["/house/api/states/todo.shopping"] = ShoppingState,
            ["/house/api/states/todo.chores"] = """{"entity_id":"todo.chores","state":"0","attributes":{}}""",
            [GetItems] = """{"service_response":{"todo.shopping":{"items":[]},"light.kitchen":{"items":[]}}}"""
        };
        var reader = (await BindAsync(host, fake, new FakeRegistry("todo.shopping", "todo.chores"))).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.Equal("""{"entity_id":["todo.shopping","todo.chores"]}""",
            Assert.Single(fake.Requests, request => request.Method == HttpMethod.Post).Body);
    }

    [Theory]
    [InlineData("""{"type":"auth_invalid","message":"secret"}""", AccountProviderFailure.ReconnectRequired)]
    [InlineData("""{"type":"auth_ok"}|{"id":1,"type":"result","success":false,"error":{"message":"secret"}}""", AccountProviderFailure.Incomplete)]
    [InlineData("""{"type":"auth_ok"}|{"id":1,"type":"result","success":true,"result":{"entities":"secret"}}""", AccountProviderFailure.Incomplete)]
    public async Task ARejectedLoginOrUnreadableRegistryReplyFailsWithoutLeakingIt(string replies, AccountProviderFailure failure)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var socket = new FakeRegistry { Replies = ["""{"type":"auth_required"}""", .. replies.Split('|')] };
        var reader = (await BindAsync(host, fake, socket)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(failure, ex.Failure);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task WithoutTheHostSocketTheTaskReaderIsNotBound()
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        var account = await BindAsync(host, new FakeServer(), socket: null);

        // Assert
        Assert.Null(account.Features.Get<ITaskReadFeature>());
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
    }

    [Theory]
    [InlineData(true, CalendarAccountAccess.ReadId)]
    [InlineData(true, HomeAccountAccess.ReadId)]
    [InlineData(false, TasksAccountAccess.ReadId)]
    public async Task WithTheHostSocketTheTaskReaderStillNeedsTheTasksGrantAndThisProvidersAccount(bool ownRow, string area)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        var socket = new FakeRegistry("todo.shopping");

        // Act
        var account = await BindAsync(host, fake, socket, new(area), ownRow);

        // Assert
        Assert.Null(account.Features.Get<ITaskReadFeature>());
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
        Assert.Empty(socket.Opened);
        Assert.Empty(fake.Requests);
    }

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddHomeAssistant());

    private static async Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, FakeServer fake, FakeRegistry? socket,
        ConnectedAccountAccess? access = null, bool ownRow = true)
    {
        var credential = new ServerAccountCredential(new Uri(Server), "Bearer synthetic-token");
        return await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, fake.Client(credential),
            access ?? TasksAccountAccess.Read, matchingProvider: ownRow, socket: socket);
    }

    /// <summary>A scripted Home Assistant WebSocket that answers the login and one registry command.</summary>
    private sealed class FakeRegistry : ICredentialSocketConnector, ICredentialSocket
    {
        private int _next;

        public FakeRegistry(params string[] entities) =>
            Replies = ["""{"type":"auth_required"}""", """{"type":"auth_ok"}""", """{"type":"event","id":7}""",
                JsonSerializer.Serialize(new
                {
                    id = 1, type = "result", success = true,
                    result = new { entity_categories = new { }, entities = entities.Select(entity => new { ei = entity, pl = "local_todo" }) }
                })];

        public string[] Replies { get; init; }
        public List<string> Opened { get; } = [];
        public List<string> Sent { get; } = [];

        public Task<ICredentialSocket> OpenAsync(string relativePath, CancellationToken ct)
        {
            Opened.Add(relativePath);
            return Task.FromResult<ICredentialSocket>(this);
        }

        public Task SendJsonAsync(JsonElement message, CancellationToken ct)
        {
            Sent.Add(message.GetRawText());
            return Task.CompletedTask;
        }

        public Task SendCredentialJsonAsync(JsonElement message, string credentialProperty, CancellationToken ct)
        {
            Sent.Add($"{message.GetRawText()}|{credentialProperty}");
            return Task.CompletedTask;
        }

        public Task<JsonElement?> ReceiveJsonAsync(CancellationToken ct) =>
            Task.FromResult<JsonElement?>(_next < Replies.Length ? JsonDocument.Parse(Replies[_next++]).RootElement : null);

        public ValueTask DisposeAsync()
        {
            _next = 0;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _bodies = new(StringComparer.Ordinal);

        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        public string this[string pathAndQuery]
        {
            set => _bodies[pathAndQuery] = value;
        }

        public void Remove(string pathAndQuery) => _bodies.Remove(pathAndQuery);

        public HttpClient Client(ServerAccountCredential credential) => new(this)
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { Authorization = AuthenticationHeaderValue.Parse(credential.Authorization!) }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, path, body));
            return _bodies.TryGetValue(path, out var json)
                ? new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"secret"}""") };
        }
    }
}
