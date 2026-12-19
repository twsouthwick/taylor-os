using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Kiota.Serialization.Json;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class GraphCalendarProviderTests
{
    private const string ClientId = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a";
    private static readonly DateTimeOffset Start = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("accepted", "declined", true)]
    [InlineData("declined", "accepted", false)]
    [InlineData("notResponded", "declined", true)]
    public void GraphUsesTheCalendarsResponseNotAnotherAttendees(string own, string other, bool blocksTime)
    {
        using var doc = JsonDocument.Parse($$$"""
            {"id":"event","iCalUId":"meeting","subject":"Meeting","isAllDay":false,"isCancelled":false,"showAs":"busy",
            "start":{"dateTime":"2026-03-09T10:00:00.0000000","timeZone":"UTC"},
            "end":{"dateTime":"2026-03-09T11:00:00.0000000","timeZone":"UTC"},
            "responseStatus":{"response":"{{{own}}}"},"attendees":[{"status":{"response":"{{{other}}}"}}]}
            """);
        var entry = GraphCalendarProvider.ParseEvent(new JsonParseNode(doc.RootElement)
            .GetObjectValue(Microsoft.Graph.Models.Event.CreateFromDiscriminatorValue));
        Assert.Equal(blocksTime, entry.BlocksTime);
        Assert.Equal(Start.AddHours(10), entry.Start);
    }

    [Theory]
    [InlineData("08:00:00", "07:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "Pacific Standard Time")]
    [InlineData("00:00:00", "00:00:00", "tzone://Microsoft/Custom")]
    public async Task ReadsCalendarViewAndPreservesAllDayDatesAcrossAClockChange(string startTime, string endTime, string zone)
    {
        var paths = new List<string>();
        using var client = new HttpClient(new StubTransport(request =>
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
                     "originalStartTimeZone":"{{zone}}"}]}
                     """,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        }));
        var calendar = Assert.Single(await ReadAsync(client));
        Assert.Equal("Personal", calendar.Name);
        Assert.Equal("/v1.0/me/calendars?%24select=id,name", paths[0]);
        Assert.StartsWith("/v1.0/me/calendars/cal/calendarView?", paths[1]);
        Assert.Contains("startDateTime=2026-03-09T00%3A00%3A00.0000000%2B00%3A00", paths[1]);
        Assert.Contains("endDateTime=2026-03-16T00%3A00%3A00.0000000%2B00%3A00", paths[1]);
        Assert.Contains("%24select=id,iCalUId,subject,start,end,originalStartTimeZone,isAllDay,isCancelled,showAs,responseStatus",
            paths[1]);
        Assert.Equal("/v1.0/me/calendars/cal/calendarView?$skiptoken=page2", paths[2]);
        var entry = Assert.Single(calendar.Events);
        Assert.Equal(new DateOnly(2026, 3, 8), entry.AllDayStart);
        Assert.Equal(new DateOnly(2026, 3, 9), entry.AllDayEnd);
    }

    [Fact]
    public async Task AShiftedAllDayEventInALegacyCustomZoneKeepsItsInstantsAndDoesNotBlockRefresh()
    {
        using var client = new HttpClient(new StubTransport(request =>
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
                  """));

        var calendar = Assert.Single(await ReadAsync(client));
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
    [InlineData("AAMkSynthetic%3d/calendarView")]
    [InlineData("AAMkOther=/calendarView")]
    [InlineData("AAMkSynthetic=/events")]
    public async Task ReadsEveryCalendarViewPageOrRejectsAnInvalidContinuation(string? finalPath)
    {
        const string root = "https://graph.microsoft.com/v1.0/me/calendars/";
        const string query = "?startDateTime=2026-03-09T00%3A00%3A00Z&endDateTime=2026-03-16T00%3A00%3A00Z&%24skip=10";
        const string continuation = root + "AAMkSynthetic=/calendarView" + query;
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
        using var client = new HttpClient(new StubTransport(request =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("outlook.timezone=\"UTC\"", Assert.Single(request.Headers.GetValues("Prefer")));
            return ++requests switch
            {
                1 => """{"value":[{"id":"AAMkSynthetic=","name":"Personal"}]}""",
                2 when uri.AbsolutePath == "/v1.0/me/calendars/AAMkSynthetic%3D/calendarView" => Page(1, continuation),
                3 when uri.AbsoluteUri == continuation => Page(2, finalPath is null ? null : root + finalPath + query),
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
        }));

        if (finalPath is not null)
        {
            var error = await Assert.ThrowsAsync<OutlookCalendarPayloadException>(() => ReadAsync(client));
            Assert.Equal("events", error.Stage);
            Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        }
        else
        {
            var calendar = Assert.Single(await ReadAsync(client));
            Assert.Equal(["event-1", "event-2"], calendar.Events.Select(e => e.Id));
        }
        Assert.Equal(3, requests);
    }

    [Theory]
    [InlineData("\"https://outside.example/v1.0/me/calendars\"")]
    [InlineData("\"http://graph.microsoft.com/v1.0/me/calendars\"")]
    [InlineData("\"https://user:secret@graph.microsoft.com/v1.0/me/calendars\"")]
    [InlineData("\"https://graph.microsoft.com/v1.0/me/messages\"")]
    [InlineData("{}")]
    public async Task RejectsInvalidContinuationsRatherThanReturningAPartialCalendarList(string nextLink)
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return $$"""{"value":[],"@odata.nextLink":{{nextLink}}}""";
        }));
        var error = await Assert.ThrowsAsync<OutlookCalendarPayloadException>(() => ReadAsync(client));
        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FollowsCalendarListPagesAndRejectsARepeatedContinuation()
    {
        const string page2 = "https://graph.microsoft.com/v1.0/me/calendars?$skiptoken=2";
        var calendarRequests = new List<string>();
        using var client = new HttpClient(new StubTransport(request =>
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
        }));

        var error = await Assert.ThrowsAsync<OutlookCalendarPayloadException>(() => ReadAsync(client));

        Assert.Equal("calendar list", error.Stage);
        Assert.Equal("$['@odata.nextLink']", error.JsonPath);
        Assert.Equal(["/v1.0/me/calendars?%24select=id,name", "/v1.0/me/calendars?$skiptoken=2"], calendarRequests);
    }

    [Fact]
    public async Task ReadsEveryCalendarListPage()
    {
        using var client = new HttpClient(new StubTransport(request => request.RequestUri!.PathAndQuery switch
        {
            "/v1.0/me/calendars?%24select=id,name" =>
                """{"value":[{"id":"a","name":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars?%24select=id,name&%24skip=10"}""",
            "/v1.0/me/calendars?%24select=id,name&%24skip=10" => """{"value":[{"id":"b","name":"B"}],"@odata.nextLink":null}""",
            _ => """{"value":[]}"""
        }));

        var calendars = await ReadAsync(client);

        Assert.Equal(["A", "B"], calendars.Select(c => c.Name));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "ReconnectRequired")]
    [InlineData(HttpStatusCode.TooManyRequests, "Throttled")]
    public async Task MapsGraphFailuresWithoutRetrying(HttpStatusCode status, string failure)
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return """{"error":{"code":"private-payload-value","message":"private-payload-value"}}""";
        }, status));

        var error = await Assert.ThrowsAsync<EmailProviderException>(() => ReadAsync(client));

        Assert.Equal(failure, error.Failure.ToString());
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("""{"error":{"code":"private-payload-value"}}""", "application/json")]
    [InlineData("<html>private-payload-value</html>", "text/html")]
    public async Task AServerErrorKeepsOnlyItsStatusAndIsNotRetried(string body, string contentType)
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return body;
        }, HttpStatusCode.ServiceUnavailable, contentType));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(client));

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
        using var client = new HttpClient(new StubTransport(_ => body, HttpStatusCode.OK, contentType));

        var error = await Assert.ThrowsAsync<OutlookCalendarPayloadException>(() => ReadAsync(client));

        Assert.Equal("calendar list", error.Stage);
        Assert.Equal(path, error.JsonPath);
    }

    [Fact]
    public async Task CancellationIsNotMappedToAProviderFailure()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new StubTransport(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return "{}";
        }));
        var provider = new GraphCalendarProvider(client, client, Settings(), Substitute.For<IDelegatedTokenRefresher>(),
            new FakeTimeProvider(Start));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ReadCalendarsAsync(
            new(Guid.NewGuid(), "synthetic-account"), new("synthetic-access", "synthetic-refresh", Start.AddDays(1), ClientId),
            Start, Start.AddDays(7), cancellation.Token));
    }

    [Fact]
    public async Task RefreshPassesTheConfiguredGrantAndClockToTheRefresherAndPropagatesFailure()
    {
        using var client = new HttpClient(new StubTransport(_ => throw new InvalidOperationException("Unexpected HTTP request.")));
        using var cancellation = new CancellationTokenSource();
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        using var readClient = new HttpClient(new StubTransport(_ => throw new InvalidOperationException("Unexpected HTTP request.")));
        var provider = new GraphCalendarProvider(readClient, client, Settings(), refresher, new FakeTimeProvider(Start));
        var grant = new DelegatedTokens("synthetic-access", "synthetic-refresh", Start, ClientId);
        var error = new EmailProviderException(EmailProviderFailure.Transient);
        refresher.RefreshAsync(client, Arg.Is<ConnectedAccountRegistration>(registration => registration.ClientId == ClientId),
            grant, Start, cancellation.Token).ThrowsAsync(error);

        var failure = await Assert.ThrowsAsync<EmailProviderException>(() =>
            provider.RefreshGrantAsync(new(Guid.NewGuid(), "synthetic-account"), grant, cancellation.Token));

        Assert.Same(error, failure);
    }

    private static Task<OutlookCalendar[]> ReadAsync(HttpClient client)
    {
        var provider = new GraphCalendarProvider(client, client, Settings(), Substitute.For<IDelegatedTokenRefresher>(),
            new FakeTimeProvider(Start));
        return provider.ReadCalendarsAsync(new(Guid.NewGuid(), "synthetic-account"),
            new("synthetic-access", "synthetic-refresh", Start.AddDays(1), ClientId), Start, Start.AddDays(7), default);
    }

    private static ConnectedAccountSettings Settings() => new(key => key switch
    {
        "GRAPH_CLIENT_ID" => ClientId,
        "GRAPH_CLIENT_SECRET" => "synthetic-secret",
        "GRAPH_TENANT_ID" => "common",
        "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
        _ => null
    });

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
