using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class GoogleCalendarProviderTests
{
    private const string ClientId = "synthetic-client.apps.googleusercontent.com";
    private static readonly DateTimeOffset Start = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("accepted", "accepted", true)]
    [InlineData("declined", "declined", false)]
    [InlineData("tentative", "tentativelyAccepted", true)]
    [InlineData("needsAction", "notResponded", true)]
    public void UsesTheSignedInUsersOwnResponseInOutlooksVocabulary(string own, string response, bool blocksTime)
    {
        var doc = Event($$$"""
            {"id":"event","iCalUID":"meeting@google.com","summary":"Meeting","status":"confirmed",
            "start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"},
            "attendees":[{"email":"other@example.test","responseStatus":"declined"},{"email":"Me@Example.test","responseStatus":"{{{own}}}"}]}
            """);

        var entry = GoogleCalendarProvider.ParseEvent(doc, "me@example.test");

        Assert.Equal(response, entry.Response);
        Assert.Equal(blocksTime, entry.BlocksTime);
        Assert.Equal(("meeting@google.com", Start.AddHours(10), Start.AddHours(11)), (entry.MeetingId, entry.Start, entry.End));
    }

    [Fact]
    public void WithoutAPrimaryCalendarNoAttendeeResponseIsTreatedAsTheUsers()
    {
        var doc = Event("""
            {"id":"event","start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"},
            "attendees":[{"email":"me@example.test","self":true,"responseStatus":"declined"}]}
            """);

        Assert.Equal("none", GoogleCalendarProvider.ParseEvent(doc, null).Response);
    }

    [Fact]
    public void MapsTransparencyCancellationAndMissingTitles()
    {
        var doc = Event("""
            {"id":"event","status":"cancelled","transparency":"transparent",
            "start":{"dateTime":"2026-03-09T10:00:00+01:00"},"end":{"dateTime":"2026-03-09T11:00:00+01:00"}}
            """);

        var entry = GoogleCalendarProvider.ParseEvent(doc, "me@example.test");

        Assert.Equal(("(No title)", "free", "none", true), (entry.Title, entry.Availability, entry.Response, entry.IsCancelled));
        Assert.Equal(Start.AddHours(9), entry.Start);
        Assert.False(entry.BlocksTime);
    }

    [Theory]
    [InlineData("""{"id":"e","start":{"date":"2026-03-09"},"end":{"dateTime":"2026-03-10T00:00:00Z"}}""")]
    [InlineData("""{"id":"e","start":{"date":"09/03/2026"},"end":{"date":"2026-03-10"}}""")]
    [InlineData("""{"id":"e","start":{"dateTime":"2026-03-09T10:00:00Z"}}""")]
    [InlineData("""{"start":{"dateTime":"2026-03-09T10:00:00Z"},"end":{"dateTime":"2026-03-09T11:00:00Z"}}""")]
    public void RejectsMalformedEvents(string json)
    {
        var doc = Event(json);
        Assert.Throws<JsonException>(() => GoogleCalendarProvider.ParseEvent(doc, "me@example.test"));
    }

    [Fact]
    public async Task ReadsEveryListedCalendarsExpandedEventsInUtcWithGetRequestsOnly()
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("www.googleapis.com", request.RequestUri!.Host);
            Assert.Equal("synthetic-access", request.Headers.Authorization?.Parameter);
            requests.Add(request.RequestUri);
            return (HttpStatusCode.OK, requests.Count switch
            {
                1 => """{"items":[{"id":"primary@example.test","summary":"Synthetic","summaryOverride":"Mine","primary":true}],"nextPageToken":"list2"}""",
                2 => """{"items":[{"id":"team#holiday@group.v.calendar.google.com","summary":"Holidays"}]}""",
                3 => """{"items":[],"nextPageToken":"events2"}""",
                4 => """
                     {"items":[{"id":"timed","summary":"Planning","start":{"dateTime":"2026-03-09T10:00:00Z"},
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
        }));

        var calendars = await ReadAsync(client);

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
        Assert.Equal("Planning", Assert.Single(calendars[0].Events).Title);
        Assert.Contains("attendees(email,responseStatus)", QueryHelpers.ParseQuery(requests[2].Query)["fields"].ToString());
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
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return (HttpStatusCode.OK, """{"items":[],"nextPageToken":"same"}""");
        }));

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(client));
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid"}}""", nameof(EmailProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"insufficientPermissions"}]}}""", nameof(EmailProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"rateLimitExceeded"}]}}""", nameof(EmailProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"try later"}}""", nameof(EmailProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"missing"}}""", nameof(EmailProviderFailure.Transient))]
    public async Task ProviderErrorsMapToTheSyncFailureKinds(HttpStatusCode status, string body, string failure)
    {
        using var client = new HttpClient(new StubTransport(_ => (status, body)));

        var error = await Assert.ThrowsAsync<EmailProviderException>(() => ReadAsync(client));

        Assert.Equal(Enum.Parse<EmailProviderFailure>(failure), error.Failure);
    }

    [Fact]
    public async Task CancellingAnInFlightReadStopsTheCalendarRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new StubTransport(async (_, ct) =>
        {
            started.SetResult();
            return await response.Task.WaitAsync(ct);
        }));
        var read = ReadAsync(client, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"items":{"id":"not-a-list"}}""")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[null]}""")]
    public async Task UnreadablePagesFailAsBadPayloads(string body)
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return (HttpStatusCode.OK, body);
        }));

        await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync(client));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task AGrantForAnotherClientRequiresReconnectBeforeAnyRequest()
    {
        using var client = new HttpClient(new StubTransport(_ => throw new InvalidOperationException("Unexpected HTTP request.")));
        var provider = new GoogleCalendarProvider(client, client, Settings(), Substitute.For<IDelegatedTokenRefresher>(), new FakeTimeProvider(Start));

        var error = await Assert.ThrowsAsync<EmailProviderException>(() => provider.ReadCalendarsAsync(new(Guid.NewGuid(), "account"),
            new("synthetic-access", "synthetic-refresh", Start.AddDays(1), "other.apps.googleusercontent.com"), Start, Start.AddDays(7), default));

        Assert.Equal(EmailProviderFailure.ReconnectRequired, error.Failure);
    }

    private static Task<OutlookCalendar[]> ReadAsync(HttpClient client, CancellationToken ct = default)
    {
        var provider = new GoogleCalendarProvider(client, client, Settings(), Substitute.For<IDelegatedTokenRefresher>(),
            new FakeTimeProvider(Start));
        return provider.ReadCalendarsAsync(new(Guid.NewGuid(), "synthetic-account"),
            new("synthetic-access", "synthetic-refresh", Start.AddDays(1), ClientId), Start, Start.AddDays(7), ct);
    }

    private static Google.Apis.Calendar.v3.Data.Event Event(string json) =>
        GoogleSdkSession.Decode<Google.Apis.Calendar.v3.Data.Event>(GoogleSdkSession.Calendar, json);

    private static ConnectedAccountSettings Settings() => new(key => key switch
    {
        "GOOGLE_CLIENT_ID" => ClientId,
        "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
        "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
        _ => null
    });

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
