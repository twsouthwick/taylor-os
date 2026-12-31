using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Home;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.HomeAssistant.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAssistantReadTests
{
    private const string ProviderId = "homeassistant";
    private const string Server = "https://assistant.example.test/house/";
    private const int MaxCalendars = 50;
    private const int MaxLists = 50;
    private const int MaxItems = 2_000;
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const string GetItems = "/house/api/services/todo/get_items?return_response";
    private const string States = "/house/api/states";
    private const string OneList = """[{"entity_id":"todo.a","state":"0","attributes":{}}]""";
    private static readonly DateTimeOffset From = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACalendarReadMapsTimedAndAllDayEventsAndDropsEntriesThatAreNotCalendars()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar"))
        {
            ["/house/api/calendars"] = """
                [{"entity_id":"calendar.family","name":"Family\u0007 calendar"},
                 {"entity_id":"sensor.front_door","name":"Front door"}]
                """,
            ["/house/api/calendars/calendar.family"] = """
                [{"summary":"Dentist","start":{"dateTime":"2026-12-03T09:30:00-08:00"},"end":{"dateTime":"2026-12-03T10:30:00-08:00"},
                  "location":"Main\u202Est clinic","uid":"dentist-1","description":"Bring card"},
                 {"summary":"Holiday","start":{"date":"2026-12-25"},"end":{"date":"2026-12-26"}}]
                """
        };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await reader.ReadCalendarsAsync(From, Until, default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal("Family calendar", calendar.Name);
        Assert.DoesNotContain("family", calendar.Id, StringComparison.OrdinalIgnoreCase);
        Assert.Collection(calendar.Events,
            timed =>
            {
                Assert.Equal("Dentist", timed.Title);
                Assert.Equal(new DateTimeOffset(2026, 12, 3, 17, 30, 0, TimeSpan.Zero), timed.Start);
                Assert.Equal(new DateTimeOffset(2026, 12, 3, 18, 30, 0, TimeSpan.Zero), timed.End);
                Assert.Null(timed.AllDayStart);
                Assert.Equal("Mainst clinic", timed.Location);
                Assert.Null(timed.WebLink);
                Assert.False(timed.IsCancelled);
            },
            allDay =>
            {
                Assert.Equal("Holiday", allDay.Title);
                Assert.Equal(new DateOnly(2026, 12, 25), allDay.AllDayStart);
                Assert.Equal(new DateOnly(2026, 12, 26), allDay.AllDayEnd);
            });
        Assert.Contains(fake.Requests, request => request.Path ==
            "/house/api/calendars/calendar.family?start=2026-12-01T00%3A00%3A00%2B00%3A00&end=2027-01-01T00%3A00%3A00%2B00%3A00");
        Assert.DoesNotContain(fake.Requests, request => request.Path.Contains("sensor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATaskReadAsksForTheToDoListsInTheStatesAndDiscardsEveryOtherState()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("todo"))
        {
            [GetItems] = """
                {"changed_states":[],"service_response":{
                  "todo.shopping":{"items":[
                    {"summary":"Milk","uid":"a1","status":"needs_action","due":"2026-12-04"},
                    {"summary":"Pick up parcel","uid":"a2","status":"completed","due":"2026-12-05T17:00:00+00:00","description":"Line one\nLine two\u0000"},
                    {"uid":"a3","status":"needs_action"}]},
                  "light.kitchen":{"items":[{"summary":"Not a task","uid":"x"}]}}}
                """,
            [States] = """
                [{"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen light"}},
                 {"entity_id":"todo.shopping","state":"2","attributes":{"icon":"mdi:cart","friendly_name":"Shopping list"}},
                 {"entity_id":"person.alex","state":"home","attributes":{"friendly_name":"Alex"}}]
                """
        };
        var account = await BindAsync(host, fake, TasksAccountAccess.Read);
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
        Assert.Equal(3, items.Select(item => item.Key.TaskId).Distinct().Count());
        var call = Assert.Single(fake.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(GetItems, call.Path);
        Assert.Equal("""{"entity_id":["todo.shopping"]}""", call.Body);
        Assert.Equal(["/house/api/config", States, GetItems], fake.Requests.Select(request => request.Path));
    }

    [Theory]
    [InlineData(CalendarAccountAccess.ReadId)]
    [InlineData(TasksAccountAccess.ReadId)]
    public async Task AServerWithoutTheIntegrationShowsNoneFoundAfterOnlyReadingItsConfiguration(string area)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("api", "frontend"));
        var account = await BindAsync(host, fake, new(area));

        // Act
        var count = area == CalendarAccountAccess.ReadId
            ? (await account.Features.Get<ICalendarReadFeature>()!.ReadCalendarsAsync(From, Until, default)).Length
            : (await account.Features.Get<ITaskReadFeature>()!.ListListsAsync(default)).Count;

        // Assert
        Assert.Equal(0, count);
        Assert.Equal(["/house/api/config"], fake.Requests.Select(request => request.Path));
    }

    [Theory]
    [InlineData(CalendarAccountAccess.ReadId)]
    [InlineData(TasksAccountAccess.ReadId)]
    public async Task AServerWithNoCalendarsOrToDoEntitiesShowsNoneFound(string area)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar", "todo"))
        {
            ["/house/api/calendars"] = "[]",
            [States] = """[{"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen light"}}]"""
        };
        var account = await BindAsync(host, fake, new(area));

        // Act
        var count = area == CalendarAccountAccess.ReadId
            ? (await account.Features.Get<ICalendarReadFeature>()!.ReadCalendarsAsync(From, Until, default)).Length
            : (await account.Features.Get<ITaskReadFeature>()!.ListListsAsync(default)).Count;

        // Assert
        Assert.Equal(0, count);
        Assert.DoesNotContain(fake.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("unknown")]
    public async Task AnOfflineToDoListFailsTheReadAsTransientWithoutAskingForItems(string state)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("todo"))
        {
            [States] = """[{"entity_id":"todo.a","state":"1","attributes":{}},{"entity_id":"todo.b","state":"STATE","attributes":{}}]"""
                .Replace("STATE", state, StringComparison.Ordinal)
        };
        var reader = (await BindAsync(host, fake, TasksAccountAccess.Read)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
        Assert.DoesNotContain(fake.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AToDoListMissingFromTheServiceResponseFailsTheRead()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("todo"))
        {
            [States] = """[{"entity_id":"todo.a","state":"1","attributes":{}},{"entity_id":"todo.b","state":"0","attributes":{}}]""",
            [GetItems] = """{"service_response":{"todo.a":{"items":[]}}}"""
        };
        var reader = (await BindAsync(host, fake, TasksAccountAccess.Read)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.Equal("""{"entity_id":["todo.a","todo.b"]}""", Assert.Single(fake.Requests, request => request.Method == HttpMethod.Post).Body);
    }

    [Fact]
    public async Task MoreToDoListsThanTheLimitFailTheReadWithoutAskingForItems()
    {
        // Arrange
        await using var host = CreateHost();
        var states = Enumerable.Range(0, MaxLists + 1).Select(index => $"{{\"entity_id\":\"todo.l{index}\",\"state\":\"0\"}}");
        var fake = new FakeServer(Config("todo")) { [States] = $"[{string.Join(',', states)}]" };
        var reader = (await BindAsync(host, fake, TasksAccountAccess.Read)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.DoesNotContain(fake.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(new[] { HomeAccountAccess.ReadId }, false, false)]
    [InlineData(new[] { CalendarAccountAccess.ReadId }, true, false)]
    [InlineData(new[] { TasksAccountAccess.ReadId }, false, true)]
    [InlineData(new[] { CalendarAccountAccess.ReadId, TasksAccountAccess.ReadId, HomeAccountAccess.ReadId }, true, true)]
    public async Task OnlyTheGrantedReadersAreBoundAndNoWritesAreOffered(string[] areas, bool calendars, bool tasks)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar", "todo"));

        // Act
        var account = await BindAsync(host, fake, new(areas));

        // Assert
        Assert.Equal(calendars, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Equal(tasks, account.Features.Get<ITaskReadFeature>() is not null);
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
        Assert.DoesNotContain(host.Services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value.Requests,
            request => request.Provider == ProviderId && request.IncludesWriteAccess);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    [InlineData(HttpStatusCode.BadRequest, AccountProviderFailure.Incomplete)]
    public async Task AFailedResponseFailsTheWholeReadWithItsKind(HttpStatusCode status, AccountProviderFailure failure)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("todo")) { [States] = OneList, Status = { [GetItems] = status } };
        var reader = (await BindAsync(host, fake, TasksAccountAccess.Read)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(failure, ex.Failure);
    }

    [Fact]
    public async Task AnUnreachableServerIsATransientFailure()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar")) { Unreachable = true };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadCalendarsAsync(From, Until, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, ex.Failure);
    }

    [Theory]
    [MemberData(nameof(UnreadableTaskResponses))]
    public async Task AnUnreadableOrOversizedToDoResponseFailsWithoutLeakingIt(string body)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("todo")) { [States] = OneList, [GetItems] = body };
        var reader = (await BindAsync(host, fake, TasksAccountAccess.Read)).Features.Get<ITaskReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ListListsAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> UnreadableTaskResponses() => new()
    {
        """{"service_response":{"todo.a":{"items":[{"summary":"secret","due":"tomorrow"}]}}}""",
        """{"service_response":{"todo.a":{"items":[{"summary":"secret","due":"2026-12-05T17:00:00"}]}}}""",
        """{"service_response":{"todo.a":"secret"}}""",
        "secret{",
        Lists(MaxLists, extra: "\"light.kitchen\":{\"items\":[]}"),
        Items(MaxItems + 1),
        "{\"service_response\":{\"todo.a\":{\"items\":[{\"summary\":\"secret\",\"description\":\"" + new string('x', MaxResponseBytes) + "\"}]}}}"
    };

    [Fact]
    public async Task MoreCalendarsThanTheLimitFailTheWholeRead()
    {
        // Arrange
        await using var host = CreateHost();
        var calendars = Enumerable.Range(0, MaxCalendars + 1)
            .Select(index => $"{{\"entity_id\":\"calendar.c{index}\",\"name\":\"C{index}\"}}");
        var fake = new FakeServer(Config("calendar")) { ["/house/api/calendars"] = $"[{string.Join(',', calendars)}]" };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadCalendarsAsync(From, Until, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.DoesNotContain(fake.Requests, request => request.Path.StartsWith("/house/api/calendars/", StringComparison.Ordinal));
    }

    private static string Lists(int count, string extra) =>
        "{\"service_response\":{" + string.Join(',', Enumerable.Range(0, count).Select(index => $"\"todo.l{index}\":{{\"items\":[]}}"))
        + "," + extra + "}}";

    private static string Items(int count) =>
        "{\"service_response\":{\"todo.a\":{\"items\":["
        + string.Join(',', Enumerable.Range(0, count).Select(index => $"{{\"summary\":\"Item {index}\",\"uid\":\"u{index}\"}}"))
        + "]}}}";

    private static string Config(params string[] components) =>
        JsonSerializer.Serialize(new { version = "2026.12.0", components });

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddHomeAssistant());

    private static async Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, FakeServer fake, ConnectedAccountAccess access)
    {
        var credential = new ServerAccountCredential(new Uri(Server), "Bearer synthetic-token");
        return await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, fake.Client(credential), access);
    }

    private sealed class FakeServer(string config) : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _bodies = new(StringComparer.Ordinal) { ["/house/api/config"] = config };

        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];
        public Dictionary<string, HttpStatusCode> Status { get; } = new(StringComparer.Ordinal);
        public bool Unreachable { get; init; }

        public string this[string pathAndQuery]
        {
            set => _bodies[pathAndQuery] = value;
        }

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
            if (Unreachable)
                throw new HttpRequestException("Connection refused.");
            if (Status.TryGetValue(path, out var status))
                return new(status) { Content = new StringContent("""{"message":"secret"}""") };
            return _bodies.TryGetValue(path, out var json) || _bodies.TryGetValue(request.RequestUri.AbsolutePath, out json)
                ? new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new(HttpStatusCode.NotFound);
        }
    }
}
