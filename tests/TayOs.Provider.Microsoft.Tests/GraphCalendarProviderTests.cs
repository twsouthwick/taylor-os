using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphCalendarProviderTests
{
    private const string CalendarViewRoot = "https://graph.microsoft.com/v1.0/me/calendars";
    private const string CalendarViewQuery = "?endDateTime=2026-03-16T00%3A00%3A00Z&startDateTime=2026-03-09T00%3A00%3A00Z&%24select=id,subject&%24skip=10";
    private static readonly DateTimeOffset Start = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("accepted", "declined", true)]
    [InlineData("declined", "accepted", false)]
    [InlineData("notResponded", "declined", true)]
    public async Task GraphUsesTheCalendarsResponseNotAnotherAttendees(string own, string other, bool blocksTime)
    {
        // Arrange
        using var transport = EventTransport($$$"""
            {"id":"event","iCalUId":"meeting","subject":"Meeting","isAllDay":false,"isCancelled":false,"showAs":"busy",
            "start":{"dateTime":"2026-03-09T10:00:00.0000000","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00.0000000","timeZone":"UTC"},
            "responseStatus":{"response":"{{{own}}}"},"attendees":[{"status":{"response":"{{{other}}}"}}]}
            """);

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        var entry = Assert.Single(Assert.Single(calendars).Events);
        Assert.Equal(blocksTime, entry.BlocksTime);
        Assert.Equal(Start.AddHours(10), entry.Start);
    }

    [Theory]
    [InlineData(",\"location\":{\"displayName\":\" Room 4 \"}", "Room 4")]
    [InlineData(",\"location\":{\"displayName\":\"\"}", null)]
    [InlineData("", null)]
    public async Task KeepsTheEventsLocationWhenItHasOne(string location, string? expected)
    {
        // Arrange
        using var transport = EventTransport($$"""
            {"id":"event","subject":"Meeting","isAllDay":false,"isCancelled":false,"showAs":"busy",
            "start":{"dateTime":"2026-03-09T10:00:00.0000000","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00.0000000","timeZone":"UTC"}{{location}}}
            """);

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        var entry = Assert.Single(Assert.Single(calendars).Events);
        Assert.Equal(expected, entry.Location);
    }

    [Theory]
    [InlineData("08:00:00", "07:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "tzone://Microsoft/Custom")]
    public async Task ReadsCalendarViewAndPreservesAllDayDatesAcrossAClockChange(string startTime, string endTime, string zone)
    {
        // Arrange
        var requests = new List<(HttpMethod Method, Uri Uri, string? Token, string[] Preferences)>();
        using var transport = new StubTransport(request =>
        {
            requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.Parameter, Preferences(request)));
            return requests.Count switch
            {
                1 => """{"value":[{"id":"cal","name":"Personal"}]}""",
                2 => """{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars/cal/calendarView?$skiptoken=page2"}""",
                3 => $$"""
                     {"value":[{"id":"all-day","iCalUId":"uid","subject":"Holiday","isAllDay":true,"isCancelled":false,"showAs":"free",
                     "start":{"dateTime":"2026-03-08T{{startTime}}","timeZone":"UTC"},"end":{"dateTime":"2026-03-09T{{endTime}}","timeZone":"UTC"},
                     "originalStartTimeZone":"{{zone}}","webLink":"https://outlook.office.com/calendar/item/all-day"}]}
                     """,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        });

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        Assert.All(requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("graph.microsoft.com", request.Uri.Host);
            Assert.Equal("synthetic-access", request.Token);
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(request.Preferences));
        });
        var paths = requests.Select(request => request.Uri.PathAndQuery).ToArray();
        var calendar = Assert.Single(calendars);
        Assert.Equal("Personal", calendar.Name);
        Assert.Equal("/v1.0/me/calendars?%24select=id,name", paths[0]);
        Assert.StartsWith("/v1.0/me/calendars/cal/calendarView?", paths[1]);
        Assert.Contains("startDateTime=2026-03-09T00%3A00%3A00.0000000%2B00%3A00", paths[1]);
        Assert.Contains("endDateTime=2026-03-16T00%3A00%3A00.0000000%2B00%3A00", paths[1]);
        Assert.Contains("%24select=id,iCalUId,subject,start,end,originalStartTimeZone,isAllDay,isCancelled,showAs,responseStatus,webLink,location",
            paths[1]);
        Assert.Equal("/v1.0/me/calendars/cal/calendarView?$skiptoken=page2", paths[2]);
        var entry = Assert.Single(calendar.Events);
        Assert.Equal("https://outlook.office.com/calendar/item/all-day", entry.WebLink);
        Assert.Equal(new DateOnly(2026, 3, 8), entry.AllDayStart);
        Assert.Equal(new DateOnly(2026, 3, 9), entry.AllDayEnd);
    }

    [Fact]
    public async Task AShiftedAllDayEventInALegacyCustomZoneKeepsItsInstantsAndDoesNotBlockRefresh()
    {
        // Arrange
        using var transport = new StubTransport(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/calendars", StringComparison.Ordinal)
                ? """{"value":[{"id":"cal","name":"Personal"}]}"""
                : """
                  {"value":[
                    {"id":"legacy","isAllDay":true,"isCancelled":false,"showAs":"busy",
                     "start":{"dateTime":"2026-03-08T08:00:00","timeZone":"UTC"},
                     "end":{"dateTime":"2026-03-09T07:00:00","timeZone":"UTC"},
                     "originalStartTimeZone":"tzone://Microsoft/Custom"},
                    {"id":"regular","isAllDay":false,"isCancelled":false,
                     "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
                     "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"}}
                  ]}
                  """);

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal(2, calendar.Events.Length);
        var legacy = calendar.Events[0];
        Assert.Equal("legacy", legacy.Id);
        Assert.Equal(Start.AddHours(-16), legacy.Start);
        Assert.Equal(Start.AddHours(7), legacy.End);
        Assert.Null(legacy.AllDayStart);
        Assert.Null(legacy.AllDayEnd);
        Assert.False(legacy.BlocksTime);
        Assert.Equal("regular", calendar.Events[1].Id);
    }

    [Fact]
    public async Task ACalendarReadIncludesEveryCalendarViewPage()
    {
        // Arrange
        var preferences = new List<string[]>();
        using var transport = PagedCalendarViewTransport(preferences);

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal(["event-1", "event-2"], calendar.Events.Select(e => e.Id));
        Assert.Equal(3, preferences.Count);
        Assert.All(preferences, values => Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(values)));
    }

    [Theory]
    [InlineData("/AAMkSynthetic%3d/calendarView")]
    [InlineData("('AAMkSynthetic=')/calendarView")]
    public async Task ACalendarReadRejectsARepeatedCalendarViewPage(string finalPath)
    {
        // Arrange
        var finalLink = CalendarViewRoot + finalPath + CalendarViewQuery;
        var preferences = new List<string[]>();
        using var transport = PagedCalendarViewTransport(preferences, finalLink);

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("events", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.StartsWith("the link repeats a page already read.", error.Detail);
        Assert.Contains($"Link: {finalLink} Request: {CalendarViewRoot}/AAMkSynthetic%3D/calendarView?", error.Detail);
        Assert.Equal(3, preferences.Count);
        Assert.All(preferences, values => Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(values)));
    }

    [Theory]
    [InlineData(true, "$.value[*].start", 2)]
    [InlineData(false, "$.value", 3)]
    public async Task AnUnreadableCalendarViewPageFailsTheWholeRead(bool invalidFirstPage, string path, int expectedRequests)
    {
        // Arrange
        const string continuation = "https://graph.microsoft.com/v1.0/me/calendars/cal/calendarView?$skiptoken=page2";
        const string validEvent = """
            {"id":"event","isAllDay":false,"isCancelled":false,
             "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
             "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"}}
            """;
        const string invalidEvent = """{"id":"event","isAllDay":false,"isCancelled":false}""";
        var firstEvent = invalidFirstPage ? invalidEvent : validEvent;
        var requests = 0;
        using var transport = new StubTransport(request => ++requests switch
        {
            1 => """{"value":[{"id":"cal","name":"Personal"}]}""",
            2 => $$"""{"value":[{{firstEvent}}],"@odata.nextLink":"{{continuation}}"}""",
            3 when request.RequestUri!.AbsoluteUri == continuation => """{"value":{}}""",
            _ => throw new InvalidOperationException("Unexpected provider request.")
        });

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("events", error.Stage);
        Assert.Equal(path, error.JsonPath);
        Assert.Equal(expectedRequests, requests);
    }

    [Theory]
    [InlineData("A+b=", "/v1.0/me/calendars/A+b=/calendarView")]
    [InlineData("A+b=", "/v1.0/me/calendars/A%2bb%3d/calendarView")]
    [InlineData("A+b=", "/v1.0/me/calendars%28%27A%2bb%3d%27%29/calendarView")]
    [InlineData("a'b/c", "/v1.0/me/calendars('a%27%27b%2Fc')/calendarView")]
    public async Task ACalendarReadFollowsContinuationsForTheSameGraphCalendarView(string calendarId, string linkPath)
    {
        // Arrange
        var link = CalendarViewLink(linkPath);
        var requests = new List<Uri>();
        using var transport = CalendarViewContinuationTransport(calendarId, link, requests);

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal(2, calendar.Events.Length);
        Assert.Equal(3, requests.Count);
    }

    [Theory]
    [InlineData("a'b", "/v1.0/me/calendars('a'b')/calendarView", "the link doesn't match the request path.")]
    [InlineData("a/b", "/v1.0/me/calendars/a/b/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/me/calendars('b')/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/me/calendars('a')/events", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/users/another/calendars('a')/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/beta/me/calendars('a')/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/me/calendars('a')/extra/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/me/extra/%2e%2e/calendars('a')/calendarView", "the link doesn't match the request path.")]
    [InlineData("a", "/v1.0/me/calendars('a')/calendarView#fragment", "the link has a fragment.")]
    [InlineData("a", "https://outside.example/v1.0/me/calendars('a')/calendarView", "the link is not HTTPS on graph.microsoft.com.")]
    [InlineData("a", "https://graph.microsoft.com:444/v1.0/me/calendars('a')/calendarView", "the link is not HTTPS on graph.microsoft.com.")]
    [InlineData("a", "http://graph.microsoft.com/v1.0/me/calendars('a')/calendarView", "the link is not HTTPS on graph.microsoft.com.")]
    public async Task ACalendarReadRejectsInvalidCalendarViewContinuations(string calendarId, string linkPath, string failure)
    {
        // Arrange
        var link = CalendarViewLink(linkPath);
        var requests = new List<Uri>();
        using var transport = CalendarViewContinuationTransport(calendarId, link, requests);

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("events", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.StartsWith(failure, error.Detail);
        Assert.Equal(2, requests.Count);
        Assert.Contains($"Link: {new Uri(link).AbsoluteUri} Request: https://graph.microsoft.com{requests[1].AbsolutePath}?", error.Detail);
    }

    [Theory]
    [InlineData("\"https://outside.example/v1.0/me/calendars\"")]
    [InlineData("\"http://graph.microsoft.com/v1.0/me/calendars\"")]
    [InlineData("\"https://user:secret@graph.microsoft.com/v1.0/me/calendars\"")]
    [InlineData("\"https://graph.microsoft.com/v1.0/me/messages\"")]
    [InlineData("\"not a link\\nforged log line\"")]
    [InlineData("{}")]
    public async Task RejectsInvalidContinuationsRatherThanReturningAPartialCalendarList(string nextLink)
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return $$"""{"value":[],"@odata.nextLink":{{nextLink}}}""";
        });

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.DoesNotContain('\n', error.Detail ?? "");
        Assert.DoesNotContain("secret", error.Detail ?? "");
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FollowsCalendarListPagesAndRejectsARepeatedContinuation()
    {
        // Arrange
        const string page2 = "https://graph.microsoft.com/v1.0/me/calendars?$skiptoken=2";
        var calendarRequests = new List<string>();
        var headers = new List<(string? Scheme, string[] Preferences)>();
        using var transport = new StubTransport(request =>
        {
            headers.Add((request.Headers.Authorization?.Scheme, Preferences(request)));
            if (request.RequestUri!.AbsolutePath != "/v1.0/me/calendars")
            {
                return """{"value":[]}""";
            }
            calendarRequests.Add(request.RequestUri.PathAndQuery);
            return calendarRequests.Count == 1
                ? $$"""{"value":[{"id":"a","name":"A"}],"@odata.nextLink":"{{page2}}"}"""
                : $$"""{"value":[{"id":"b","name":"B"}],"@odata.nextLink":"{{page2}}"}""";
        });

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.Equal(["/v1.0/me/calendars?%24select=id,name", "/v1.0/me/calendars?$skiptoken=2"], calendarRequests);
        Assert.All(headers, header =>
        {
            Assert.Equal("Bearer", header.Scheme);
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(header.Preferences));
        });
    }

    [Fact]
    public async Task ReadsEveryCalendarListPage()
    {
        // Arrange
        using var transport = new StubTransport(request => request.RequestUri!.PathAndQuery switch
        {
            "/v1.0/me/calendars?%24select=id,name" =>
                """{"value":[{"id":"a","name":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars?%24select=id,name&%24skip=10"}""",
            "/v1.0/me/calendars?%24select=id,name&%24skip=10" => """{"value":[{"id":"b","name":"B"}],"@odata.nextLink":null}""",
            _ => """{"value":[]}"""
        });

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        Assert.Equal(["A", "B"], calendars.Select(c => c.Name));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "ReconnectRequired")]
    [InlineData(HttpStatusCode.TooManyRequests, "Throttled")]
    public async Task MapsGraphFailuresWithoutRetrying(HttpStatusCode status, string failure)
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return """{"error":{"code":"private-payload-value","message":"private-payload-value"}}""";
        }, status);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal(failure, error.Failure.ToString());
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("""{"error":{"code":"private-payload-value"}}""", "application/json")]
    [InlineData("<html>private-payload-value</html>", "text/html")]
    public async Task AServerErrorKeepsOnlyItsStatusAndIsNotRetried(string body, string contentType)
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return body;
        }, HttpStatusCode.ServiceUnavailable, contentType);

        // Act
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.DoesNotContain("private-payload-value", error.Message);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("""{"value":[{"id":"cal","name":"private-payload-value"}""", "application/json", "$")]
    [InlineData("""{"value":[]}""", "text/plain", "$")]
    [InlineData("""[]""", "application/json", "$")]
    [InlineData("""{"value":{}}""", "application/json", "$.value")]
    public async Task UnreadableCalendarListsFailAtAParserOwnedPath(string body, string contentType, string path)
    {
        // Arrange
        using var transport = new StubTransport(_ => body, HttpStatusCode.OK, contentType);

        // Act
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal("calendar list", error.Stage);
        Assert.Equal(path, error.JsonPath);
    }

    [Fact]
    public async Task CancellationIsNotMappedToAProviderFailure()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        using var transport = new StubTransport(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return "{}";
        });

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(transport, cancellation.Token));
    }

    [Fact]
    public async Task AGrantFromAnotherAppRegistrationMustReconnectWithoutARequest()
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return "{}";
        });

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport, isCurrentClient: false));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, error.Failure);
        Assert.Equal(0, requests);
    }

    private static StubTransport EventTransport(string json) =>
        new(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/calendars", StringComparison.Ordinal)
                ? """{"value":[{"id":"cal","name":"Personal"}]}"""
                : $$"""{"value":[{{json}}]}""");

    private static StubTransport PagedCalendarViewTransport(List<string[]> preferences, string? finalLink = null)
    {
        const string continuation = CalendarViewRoot + "('AAMkSynthetic=')/calendarView" + CalendarViewQuery;
        return new StubTransport(request =>
        {
            var uri = request.RequestUri!;
            preferences.Add(Preferences(request));
            return preferences.Count switch
            {
                1 => """{"value":[{"id":"AAMkSynthetic=","name":"Personal"}]}""",
                2 when uri.AbsolutePath == "/v1.0/me/calendars/AAMkSynthetic%3D/calendarView" => Page(1, continuation),
                3 when uri.AbsoluteUri == continuation => Page(2, finalLink),
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        });

        static string Page(int number, string? next)
        {
            var link = next is null ? "" : $",\"@odata.nextLink\":{JsonSerializer.Serialize(next)}";
            return $$"""
                {"value":[{"id":"event-{{number}}","isAllDay":false,"isCancelled":false,
                "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
                "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"} }]{{link}}
                }
                """;
        }
    }

    private static string CalendarViewLink(string path) =>
        (path.StartsWith('/') ? "https://graph.microsoft.com" + path : path) + "?%24skip=10";

    private static StubTransport CalendarViewContinuationTransport(string calendarId, string link, List<Uri> requests)
    {
        return new StubTransport(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri);
            return requests.Count switch
            {
                1 => $$"""{"value":[{"id":{{JsonSerializer.Serialize(calendarId)}},"name":"Personal"}]}""",
                2 => Page("first", link),
                3 when uri.AbsoluteUri == link => Page("second", null),
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        });

        static string Page(string id, string? next) => $$"""
            {"value":[{"id":{{JsonSerializer.Serialize(id)}},"isAllDay":false,"isCancelled":false,
            "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"} }],"@odata.nextLink":{{JsonSerializer.Serialize(next)}} }
            """;
    }

    private static string[] Preferences(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Prefer", out var values) ? values.ToArray() : [];

    private static async Task<ProviderCalendar[]> ReadAsync(HttpMessageHandler transport, CancellationToken ct = default,
        bool isCurrentClient = true)
    {
        var builder = MicrosoftTestServices.CreateBuilder();
        builder.Services.AddHttpClient(MicrosoftTestServices.CalendarClient).ConfigurePrimaryHttpMessageHandler(() => transport);
        using var host = builder.Build();
        using var accountClient = MicrosoftTestServices.UnusedAccountClient("Calendar reads");
        var feature = MicrosoftTestServices.Bind<ICalendarReadFeature>(host.Services, accountClient, "synthetic-access",
            isCurrentClient: isCurrentClient);
        return await feature.ReadCalendarsAsync(Start, Start.AddDays(7), ct);
    }

    private sealed class StubTransport(Func<HttpRequestMessage, string> respond, HttpStatusCode status = HttpStatusCode.OK,
        string contentType = "application/json") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(respond(request), System.Text.Encoding.UTF8, contentType)
            });
    }
}
