using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphCalendarProviderTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("accepted", "declined", true)]
    [InlineData("declined", "accepted", false)]
    [InlineData("notResponded", "declined", true)]
    public async Task GraphUsesTheCalendarsResponseNotAnotherAttendees(string own, string other, bool blocksTime)
    {
        var entry = await ReadEventAsync($$$"""
            {"id":"event","iCalUId":"meeting","subject":"Meeting","isAllDay":false,"isCancelled":false,"showAs":"busy",
            "start":{"dateTime":"2026-03-09T10:00:00.0000000","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00.0000000","timeZone":"UTC"},
            "responseStatus":{"response":"{{{own}}}"},"attendees":[{"status":{"response":"{{{other}}}"}}]}
            """);
        Assert.Equal(blocksTime, entry.BlocksTime);
        Assert.Equal(Start.AddHours(10), entry.Start);
    }

    [Theory]
    [InlineData(",\"location\":{\"displayName\":\" Room 4 \"}", "Room 4")]
    [InlineData(",\"location\":{\"displayName\":\"\"}", null)]
    [InlineData("", null)]
    public async Task KeepsTheEventsLocationWhenItHasOne(string location, string? expected)
    {
        var entry = await ReadEventAsync($$"""
            {"id":"event","subject":"Meeting","isAllDay":false,"isCancelled":false,"showAs":"busy",
            "start":{"dateTime":"2026-03-09T10:00:00.0000000","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00.0000000","timeZone":"UTC"}{{location}}}
            """);

        Assert.Equal(expected, entry.Location);
    }

    [Theory]
    [InlineData("08:00:00", "07:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "tzone://Microsoft/Custom")]
    public async Task ReadsCalendarViewAndPreservesAllDayDatesAcrossAClockChange(string startTime, string endTime, string zone)
    {
        var paths = new List<string>();
        using var transport = new StubTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.Equal("synthetic-access", request.Headers.Authorization?.Parameter);
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(request.Headers.GetValues("Prefer")));
            paths.Add(request.RequestUri.PathAndQuery);
            return paths.Count switch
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
        var calendar = Assert.Single(await ReadAsync(transport));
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

        var calendar = Assert.Single(await ReadAsync(transport));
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

    [Theory]
    [InlineData(null)]
    [InlineData("/AAMkSynthetic%3d/calendarView")]
    [InlineData("('AAMkSynthetic=')/calendarView")]
    public async Task ReadsEveryCalendarViewPageOrRejectsARepeatedPage(string? finalPath)
    {
        const string root = "https://graph.microsoft.com/v1.0/me/calendars";
        const string query = "?endDateTime=2026-03-16T00%3A00%3A00Z&startDateTime=2026-03-09T00%3A00%3A00Z&%24select=id,subject&%24skip=10";
        const string continuation = root + "('AAMkSynthetic=')/calendarView" + query;
        var finalLink = finalPath is null ? null : root + finalPath + query;
        string Page(int number, string? next)
        {
            var link = next is null ? "" : $",\"@odata.nextLink\":{JsonSerializer.Serialize(next)}";
            return $$"""
                {"value":[{"id":"event-{{number}}","isAllDay":false,"isCancelled":false,
                "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
                "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"} }]{{link}}
                }
                """;
        }

        var requests = 0;
        using var transport = new StubTransport(request =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(request.Headers.GetValues("Prefer")));
            return ++requests switch
            {
                1 => """{"value":[{"id":"AAMkSynthetic=","name":"Personal"}]}""",
                2 when uri.AbsolutePath == "/v1.0/me/calendars/AAMkSynthetic%3D/calendarView" => Page(1, continuation),
                3 when uri.AbsoluteUri == continuation => Page(2, finalLink),
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        });

        if (finalPath is not null)
        {
            var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));
            Assert.Equal("events", error.Stage);
            Assert.Equal("$['@odata.nextLink']", error.JsonPath);
            Assert.StartsWith("the link repeats a page already read.", error.Detail);
            Assert.Contains($"Link: {finalLink} Request: {root}/AAMkSynthetic%3D/calendarView?", error.Detail);
        }
        else
        {
            var calendar = Assert.Single(await ReadAsync(transport));
            Assert.Equal(["event-1", "event-2"], calendar.Events.Select(e => e.Id));
        }
        Assert.Equal(3, requests);
    }

    [Theory]
    [InlineData(true, "$.value[*].start", 2)]
    [InlineData(false, "$.value", 3)]
    public async Task AnUnreadableCalendarViewPageFailsTheWholeRead(bool invalidFirstPage, string path, int expectedRequests)
    {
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

        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        Assert.Equal("events", error.Stage);
        Assert.Equal(path, error.JsonPath);
        Assert.Equal(expectedRequests, requests);
    }

    [Theory]
    [InlineData("A+b=", "/v1.0/me/calendars/A+b=/calendarView")]
    [InlineData("A+b=", "/v1.0/me/calendars/A%2bb%3d/calendarView")]
    [InlineData("A+b=", "/v1.0/me/calendars%28%27A%2bb%3d%27%29/calendarView")]
    [InlineData("a'b/c", "/v1.0/me/calendars('a%27%27b%2Fc')/calendarView")]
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
    public async Task CalendarPagingRequiresTheSameGraphCalendarView(string calendarId, string linkPath, string? failure = null)
    {
        var link = (linkPath.StartsWith('/') ? "https://graph.microsoft.com" + linkPath : linkPath) + "?%24skip=10";
        string? requestPath = null;
        var requests = 0;
        using var transport = new StubTransport(request =>
        {
            if (++requests == 2)
            {
                requestPath = request.RequestUri!.AbsolutePath;
            }
            return requests switch
            {
                1 => $$"""{"value":[{"id":{{JsonSerializer.Serialize(calendarId)}},"name":"Personal"}]}""",
                2 => Page("first", link),
                3 when request.RequestUri!.AbsoluteUri == link => Page("second", null),
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        });

        if (failure is null)
        {
            var calendar = Assert.Single(await ReadAsync(transport));
            Assert.Equal(2, calendar.Events.Length);
            Assert.Equal(3, requests);
        }
        else
        {
            var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));
            Assert.Equal("events", error.Stage);
            Assert.Equal("$['@odata.nextLink']", error.JsonPath);
            Assert.StartsWith(failure, error.Detail);
            Assert.Contains($"Link: {new Uri(link).AbsoluteUri} Request: https://graph.microsoft.com{requestPath}?", error.Detail);
            Assert.Equal(2, requests);
        }

        static string Page(string id, string? next) => $$"""
            {"value":[{"id":{{JsonSerializer.Serialize(id)}},"isAllDay":false,"isCancelled":false,
            "start":{"dateTime":"2026-03-09T10:00:00","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00","timeZone":"UTC"} }],"@odata.nextLink":{{JsonSerializer.Serialize(next)}} }
            """;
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
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return $$"""{"value":[],"@odata.nextLink":{{nextLink}}}""";
        });
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));
        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.DoesNotContain('\n', error.Detail ?? "");
        Assert.DoesNotContain("secret", error.Detail ?? "");
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FollowsCalendarListPagesAndRejectsARepeatedContinuation()
    {
        const string page2 = "https://graph.microsoft.com/v1.0/me/calendars?$skiptoken=2";
        var calendarRequests = new List<string>();
        using var transport = new StubTransport(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(request.Headers.GetValues("Prefer")));
            if (request.RequestUri!.AbsolutePath != "/v1.0/me/calendars")
            {
                return """{"value":[]}""";
            }
            calendarRequests.Add(request.RequestUri.PathAndQuery);
            return calendarRequests.Count == 1
                ? $$"""{"value":[{"id":"a","name":"A"}],"@odata.nextLink":"{{page2}}"}"""
                : $$"""{"value":[{"id":"b","name":"B"}],"@odata.nextLink":"{{page2}}"}""";
        });

        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.Equal(["/v1.0/me/calendars?%24select=id,name", "/v1.0/me/calendars?$skiptoken=2"], calendarRequests);
    }

    [Fact]
    public async Task ReadsEveryCalendarListPage()
    {
        using var transport = new StubTransport(request => request.RequestUri!.PathAndQuery switch
        {
            "/v1.0/me/calendars?%24select=id,name" =>
                """{"value":[{"id":"a","name":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars?%24select=id,name&%24skip=10"}""",
            "/v1.0/me/calendars?%24select=id,name&%24skip=10" => """{"value":[{"id":"b","name":"B"}],"@odata.nextLink":null}""",
            _ => """{"value":[]}"""
        });

        var calendars = await ReadAsync(transport);

        Assert.Equal(["A", "B"], calendars.Select(c => c.Name));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "ReconnectRequired")]
    [InlineData(HttpStatusCode.TooManyRequests, "Throttled")]
    public async Task MapsGraphFailuresWithoutRetrying(HttpStatusCode status, string failure)
    {
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return """{"error":{"code":"private-payload-value","message":"private-payload-value"}}""";
        }, status);

        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport));

        Assert.Equal(failure, error.Failure.ToString());
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("""{"error":{"code":"private-payload-value"}}""", "application/json")]
    [InlineData("<html>private-payload-value</html>", "text/html")]
    public async Task AServerErrorKeepsOnlyItsStatusAndIsNotRetried(string body, string contentType)
    {
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return body;
        }, HttpStatusCode.ServiceUnavailable, contentType);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(transport));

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
        using var transport = new StubTransport(_ => body, HttpStatusCode.OK, contentType);

        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => ReadAsync(transport));

        Assert.Equal("calendar list", error.Stage);
        Assert.Equal(path, error.JsonPath);
    }

    [Fact]
    public async Task CancellationIsNotMappedToAProviderFailure()
    {
        using var cancellation = new CancellationTokenSource();
        using var transport = new StubTransport(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return "{}";
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(transport, cancellation.Token));
    }

    [Fact]
    public async Task AGrantFromAnotherAppRegistrationMustReconnectWithoutARequest()
    {
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return "{}";
        });

        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport, isCurrentClient: false));

        Assert.Equal(AccountProviderFailure.ReconnectRequired, error.Failure);
        Assert.Equal(0, requests);
    }

    private static async Task<CalendarEvent> ReadEventAsync(string json)
    {
        using var transport = new StubTransport(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/calendars", StringComparison.Ordinal)
                ? """{"value":[{"id":"cal","name":"Personal"}]}"""
                : $$"""{"value":[{{json}}]}""");
        return Assert.Single(Assert.Single(await ReadAsync(transport)).Events);
    }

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
