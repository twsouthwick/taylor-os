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
    private const int MaxEvents = 5_000;
    private const int MaxResponseBytes = 4 * 1024 * 1024;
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
        Assert.Contains(fake.Requests, request => request.Path == Events("calendar.family"));
        Assert.DoesNotContain(fake.Requests, request => request.Path.Contains("sensor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerWithoutTheCalendarIntegrationShowsNoneFoundAfterOnlyReadingItsConfiguration()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("api", "frontend"));
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await reader.ReadCalendarsAsync(From, Until, default);

        // Assert
        Assert.Empty(calendars);
        Assert.Equal(["/house/api/config"], fake.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task AServerWithNoCalendarsShowsNoneFound()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar")) { ["/house/api/calendars"] = "[]" };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await reader.ReadCalendarsAsync(From, Until, default);

        // Assert
        Assert.Empty(calendars);
    }

    [Theory]
    [InlineData(new[] { HomeAccountAccess.ReadId }, false)]
    [InlineData(new[] { CalendarAccountAccess.ReadId }, true)]
    [InlineData(new[] { TasksAccountAccess.ReadId }, false)]
    [InlineData(new[] { CalendarAccountAccess.ReadId, TasksAccountAccess.ReadId, HomeAccountAccess.ReadId }, true)]
    public async Task OnlyAGrantedCalendarReaderIsBoundAndNoWritesAreOffered(string[] areas, bool calendars)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar", "todo"));

        // Act
        var account = await BindAsync(host, fake, new(areas));

        // Assert
        Assert.Equal(calendars, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Null(account.Features.Get<ITaskReadFeature>());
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
        var fake = new FakeServer(Config("calendar"))
        {
            ["/house/api/calendars"] = """[{"entity_id":"calendar.a","name":"A"},{"entity_id":"calendar.b","name":"B"}]""",
            ["/house/api/calendars/calendar.a"] = "[]",
            Status = { [Events("calendar.b")] = status }
        };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadCalendarsAsync(From, Until, default));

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
    [MemberData(nameof(UnreadableEventResponses))]
    public async Task AnUnreadableOrOversizedEventResponseFailsWithoutLeakingIt(string body)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer(Config("calendar"))
        {
            ["/house/api/calendars"] = """[{"entity_id":"calendar.a","name":"A"}]""",
            ["/house/api/calendars/calendar.a"] = body
        };
        var reader = (await BindAsync(host, fake, CalendarAccountAccess.Read)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => reader.ReadCalendarsAsync(From, Until, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, ex.Failure);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> UnreadableEventResponses() => new()
    {
        """[{"summary":"secret","start":{"dateTime":"tomorrow"},"end":{"dateTime":"2026-12-03T10:30:00Z"}}]""",
        """[{"summary":"secret","start":{"dateTime":"2026-12-03T09:30:00"},"end":{"dateTime":"2026-12-03T10:30:00"}}]""",
        """[{"summary":"secret","start":{"date":"2026-12-25"},"end":{"dateTime":"2026-12-26T00:00:00Z"}}]""",
        """[{"summary":"secret","start":{"dateTime":"2026-12-03T11:00:00Z"},"end":{"dateTime":"2026-12-03T10:00:00Z"}}]""",
        """["secret"]""",
        "secret[",
        Events(MaxEvents + 1),
        "[{\"summary\":\"" + new string('x', MaxResponseBytes) + "\",\"start\":{\"date\":\"2026-12-25\"},\"end\":{\"date\":\"2026-12-26\"}}]"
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

    private static string Events(string entity) =>
        $"/house/api/calendars/{entity}?start=2026-12-01T00%3A00%3A00%2B00%3A00&end=2027-01-01T00%3A00%3A00%2B00%3A00";

    private static string Events(int count) =>
        "[" + string.Join(',', Enumerable.Range(0, count).Select(index =>
            $"{{\"summary\":\"E{index}\",\"uid\":\"u{index}\",\"start\":{{\"date\":\"2026-12-25\"}},\"end\":{{\"date\":\"2026-12-26\"}}}}")) + "]";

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
