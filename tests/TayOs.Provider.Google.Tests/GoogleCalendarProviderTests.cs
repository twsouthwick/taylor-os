using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GoogleCalendarProviderTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("accepted", "accepted", true)]
    [InlineData("declined", "declined", false)]
    [InlineData("tentative", "tentativelyAccepted", true)]
    [InlineData("needsAction", "notResponded", true)]
    public async Task UsesTheSignedInUsersOwnResponseInOutlooksVocabulary(string own, string response, bool blocksTime)
    {
        // Arrange
        var json = $$$"""
            {"id":"event","iCalUID":"meeting@google.com","summary":"Meeting","status":"confirmed",
            "start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"},
            "attendees":[{"email":"other@example.test","responseStatus":"declined"},{"email":"Me@Example.test","responseStatus":"{{{own}}}"}]}
            """;

        // Act
        var entry = await ReadEventAsync(json);

        // Assert
        Assert.Equal(response, entry.Response);
        Assert.Equal(blocksTime, entry.BlocksTime);
        Assert.Equal(("meeting@google.com", Start.AddHours(10), Start.AddHours(11)), (entry.MeetingId, entry.Start, entry.End));
    }

    [Theory]
    [InlineData(",\"location\":\" 1 Main St \"", "1 Main St")]
    [InlineData(",\"location\":\" \"", null)]
    [InlineData("", null)]
    public async Task KeepsTheEventsLocationWhenItHasOne(string location, string? expected)
    {
        // Arrange
        var json = $$"""
            {"id":"event","start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"}{{location}}}
            """;

        // Act
        var entry = await ReadEventAsync(json);

        // Assert
        Assert.Equal(expected, entry.Location);
    }

    [Fact]
    public async Task WithoutAPrimaryCalendarNoAttendeeResponseIsTreatedAsTheUsers()
    {
        // Arrange
        const string json = """
            {"id":"event","start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"},
            "attendees":[{"email":"me@example.test","self":true,"responseStatus":"declined"}]}
            """;

        // Act
        var entry = await ReadEventAsync(json, primary: false);

        // Assert
        Assert.Equal("none", entry.Response);
    }

    [Fact]
    public async Task MapsTransparencyCancellationAndMissingTitles()
    {
        // Arrange
        const string json = """
            {"id":"event","status":"cancelled","transparency":"transparent",
            "start":{"dateTime":"2026-03-09T10:00:00+01:00"},"end":{"dateTime":"2026-03-09T11:00:00+01:00"}}
            """;

        // Act
        var entry = await ReadEventAsync(json);

        // Assert
        Assert.Equal(("(No title)", "free", "none", true), (entry.Title, entry.Availability, entry.Response, entry.IsCancelled));
        Assert.Equal(Start.AddHours(9), entry.Start);
        Assert.False(entry.BlocksTime);
    }

    [Theory]
    [InlineData("""{"id":"e","start":{"date":"2026-03-09"},"end":{"dateTime":"2026-03-10T00:00:00Z"}}""")]
    [InlineData("""{"id":"e","start":{"date":"09/03/2026"},"end":{"date":"2026-03-10"}}""")]
    [InlineData("""{"id":"e","start":{"dateTime":"2026-03-09T10:00:00Z"}}""")]
    [InlineData("""{"start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"}}""")]
    public async Task RejectsMalformedEvents(string json)
    {
        // Arrange
        var read = () => ReadEventAsync(json);

        // Act & Assert
        await Assert.ThrowsAsync<JsonException>(read);
    }

    [Fact]
    public async Task ReadsEveryListedCalendarsExpandedEventsInUtcWithGetRequestsOnly()
    {
        // Arrange
        var requests = new List<Uri>();
        var sent = new List<(HttpMethod Method, string Host, string? Token)>();
        using var transport = new StubTransport(request =>
        {
            sent.Add((request.Method, request.RequestUri!.Host, request.Headers.Authorization?.Parameter));
            requests.Add(request.RequestUri);
            return (HttpStatusCode.OK, requests.Count switch
            {
                1 => """{"items":[{"id":"primary@example.test","summary":"Synthetic","summaryOverride":"Mine","primary":true}],"nextPageToken":"list2"}""",
                2 => """{"items":[{"id":"team#holiday@group.v.calendar.google.com","summary":"Holidays"}]}""",
                3 => """{"items":[],"nextPageToken":"events2"}""",
                4 => """
                     {"items":[{"id":"timed","summary":"Planning","htmlLink":"https://calendar.google.com/calendar/event?eid=timed","start":{"dateTime":"2026-03-09T10:00:00Z"},
                     "end":{"dateTime":"2026-03-09T11:00:00Z"}}]}
                     """,
                5 => """
                     {"items":[{"id":"holiday","summary":"Holiday","transparency":"transparent","start":{"date":"2026-03-10"},"end":{"date":"2026-03-11"}},
                     {"id":"shared","summary":"Shared","start":{"dateTime":"2026-03-09T12:00:00Z"},"end":{"dateTime":"2026-03-09T13:00:00Z"},
                     "attendees":[{"email":"team#holiday@group.v.calendar.google.com","self":true,"responseStatus":"accepted"},
                     {"email":"primary@example.test","responseStatus":"declined"}]}]}
                     """,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            });
        });

        // Act
        var calendars = await ReadAsync(transport);

        // Assert
        Assert.All(sent, request => Assert.Equal((HttpMethod.Get, "www.googleapis.com", "synthetic-access"), request));
        Assert.Equal([("primary@example.test", "Mine"), ("team#holiday@group.v.calendar.google.com", "Holidays")],
            calendars.Select(c => (c.Id, c.Name)));
        Assert.Equal("/calendar/v3/users/me/calendarList", requests[0].AbsolutePath);
        Assert.Equal("list2", QueryHelpers.ParseQuery(requests[1].Query)["pageToken"].ToString());
        var events = QueryHelpers.ParseQuery(requests[2].Query);
        Assert.Equal("/calendar/v3/calendars/primary%40example.test/events", requests[2].AbsolutePath);
        Assert.Equal(("true", "UTC", "2026-03-09T00:00:00Z", "2026-03-16T00:00:00Z"),
            (events["singleEvents"].ToString(), events["timeZone"].ToString(), events["timeMin"].ToString(), events["timeMax"].ToString()));
        Assert.Equal("events2", QueryHelpers.ParseQuery(requests[3].Query)["pageToken"].ToString());
        Assert.Equal("/calendar/v3/calendars/team%23holiday%40group.v.calendar.google.com/events", requests[4].AbsolutePath);
        var planning = Assert.Single(calendars[0].Events);
        Assert.Equal("Planning", planning.Title);
        Assert.Equal("https://calendar.google.com/calendar/event?eid=timed", planning.WebLink);
        Assert.Contains("htmlLink,location,attendees(email,responseStatus)", events["fields"].ToString());
        var holiday = calendars[1].Events[0];
        // On a shared calendar, Google marks that calendar's attendee as self; the user's own declined response wins.
        var shared = calendars[1].Events[1];
        Assert.Equal("declined", shared.Response);
        Assert.False(shared.BlocksTime);
        Assert.Equal((new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 11)), (holiday.AllDayStart, holiday.AllDayEnd));
        Assert.Equal(Start.AddDays(1), holiday.Start);
        Assert.False(holiday.BlocksTime);
    }

    [Fact]
    public async Task ARepeatedPageTokenStopsTheRead()
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return (HttpStatusCode.OK, """{"items":[],"nextPageToken":"same"}""");
        });

        // Act
        var error = await Record.ExceptionAsync(() => ReadAsync(transport));

        // Assert
        Assert.IsType<JsonException>(error);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid"}}""", nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"insufficientPermissions"}]}}""", nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"rateLimitExceeded"}]}}""", nameof(AccountProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"try later"}}""", nameof(AccountProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"missing"}}""", nameof(AccountProviderFailure.Transient))]
    public async Task ProviderErrorsMapToTheSyncFailureKinds(HttpStatusCode status, string body, string failure)
    {
        // Arrange
        using var transport = new StubTransport(_ => (status, body));

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport));

        // Assert
        Assert.Equal(Enum.Parse<AccountProviderFailure>(failure), error.Failure);
    }

    [Fact]
    public async Task CancellingAnInFlightReadStopsTheCalendarRequest()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new StubTransport(async (_, ct) =>
        {
            started.SetResult();
            return await response.Task.WaitAsync(ct);
        });
        var read = ReadAsync(transport, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        await cancellation.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"items":{"id":"not-a-list"}}""")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[null]}""")]
    public async Task UnreadablePagesFailAsBadPayloads(string body)
    {
        // Arrange
        var requests = 0;
        using var transport = new StubTransport(_ =>
        {
            requests++;
            return (HttpStatusCode.OK, body);
        });

        // Act
        var error = await Record.ExceptionAsync(() => ReadAsync(transport));

        // Assert
        Assert.IsAssignableFrom<JsonException>(error);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task AGrantForAnotherClientRequiresReconnectBeforeAnyRequest()
    {
        // Arrange
        using var transport = new StubTransport(_ => throw new InvalidOperationException("Unexpected HTTP request."));

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(transport, isCurrentClient: false));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, error.Failure);
    }

    private static async Task<CalendarEvent> ReadEventAsync(string json, bool primary = true)
    {
        using var transport = new StubTransport(request => request.RequestUri!.AbsolutePath switch
        {
            "/calendar/v3/users/me/calendarList" => (HttpStatusCode.OK, $$"""
                {"items":[{"id":"me@example.test","summary":"Mine","primary":{{(primary ? "true" : "false")}}}]}
                """),
            "/calendar/v3/calendars/me%40example.test/events" => (HttpStatusCode.OK, $$"""{"items":[{{json}}]}"""),
            _ => throw new InvalidOperationException("Unexpected provider request.")
        });
        return Assert.Single(Assert.Single(await ReadAsync(transport)).Events);
    }

    private static async Task<ProviderCalendar[]> ReadAsync(HttpMessageHandler transport, CancellationToken ct = default,
        bool isCurrentClient = true)
    {
        var builder = GoogleTestServices.CreateBuilder();
        builder.Services.AddHttpClient("GoogleCalendarProvider").ConfigurePrimaryHttpMessageHandler(() => transport);
        using var host = builder.Build();
        var services = host.Services;
        using var accountClient = new HttpClient(new StubTransport(_ =>
            throw new InvalidOperationException("Calendar must use its named HTTP client.")));
        var feature = GoogleTestServices.Bind<ICalendarReadFeature>(services, accountClient, "synthetic-access", isCurrentClient);
        return await feature.ReadCalendarsAsync(Start, Start.AddDays(7), ct);
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public StubTransport(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : this((request, _) =>
        {
            var (status, body) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        })
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
