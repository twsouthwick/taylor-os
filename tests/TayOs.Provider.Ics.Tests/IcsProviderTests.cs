using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.Ics.Tests;

[Trait("Category", "Unit")]
public sealed class IcsProviderTests
{
    private const string Link = "https://calendar.example.test/private/secret-path.ics?key=secret-query";
    private static DateTimeOffset Day(int day) => new(2027, 3, day, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AFeedExpandsExceptionsAndPreservesFloatingAndDateOnlyEvents()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(_ => Response());
        var feature = Assert.IsAssignableFrom<ICalendarReadFeature>((await BindAsync(host, client)).Features.Get<ICalendarReadFeature>());
        var localZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(28), Day(31).AddDays(3), default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal("My school", calendar.Name);
        Assert.Equal(["School holiday", "Practice", "Morning bell", "Moved practice", "Market", "Practice"],
            calendar.Events.Select(item => item.Title));

        var holiday = calendar.Events[0];
        Assert.Equal(new DateOnly(2027, 3, 27), holiday.AllDayStart);
        Assert.Equal(new DateOnly(2027, 3, 29), holiday.AllDayEnd);
        Assert.Equal(Day(28).AddHours(6.5), calendar.Events[1].Start);
        Assert.Equal(Day(30).AddHours(8.5), calendar.Events[3].Start);
        Assert.Equal(Day(30).AddHours(13), calendar.Events[4].Start);
        Assert.Equal(Day(31).AddDays(2).AddHours(6.5), calendar.Events[5].Start);

        var bell = calendar.Events[2];
        Assert.True(bell.IsFloating);
        Assert.Equal("free", bell.Availability);
        var local = bell.ResolveFloating(localZone);
        Assert.Equal(Day(28).AddHours(12.75), local.Start.ToUniversalTime());
        Assert.Equal(TimeSpan.FromMinutes(15), local.End - local.Start);
        Assert.Equal(calendar.Events.Length, calendar.Events.DistinctBy(item => item.Id).Count());
    }

    [Fact]
    public async Task AnEarlierWindowIncludesTheFirstPractice()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(_ => Response());
        var feature = Assert.IsAssignableFrom<ICalendarReadFeature>((await BindAsync(host, client)).Features.Get<ICalendarReadFeature>());
        await feature.ReadCalendarsAsync(Day(28), Day(31).AddDays(3), default);

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(27), Day(28), default);

        // Assert
        var earlier = Assert.Single(calendars);
        Assert.Equal(Day(27).AddHours(7.5), Assert.Single(earlier.Events, item => item.Title == "Practice").Start);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task AGrantForThisProviderBindsOnlyTheAllowedCalendarReadFeature(bool ownRow, bool allowed, bool read)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(_ => throw new InvalidOperationException("Binding must not fetch."));

        // Act
        var account = await BindAsync(host, client, ownRow, allowed);

        // Assert
        Assert.Equal(read, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
    }

    [Fact]
    public async Task RangeOverrideShiftsSubsequentInstancesButNotTheEarlierSlot()
    {
        // Arrange
        const string body = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Taylor OS tests//Range fixture//EN
            BEGIN:VEVENT
            UID:series
            DTSTART:20270327T090000Z
            DURATION:PT1H
            RRULE:FREQ=DAILY;COUNT=3
            SUMMARY:Before
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID;RANGE=THISANDFUTURE:20270328T090000Z
            DTSTART:20270328T110000Z
            DURATION:PT2H
            SUMMARY:After
            END:VEVENT
            END:VCALENDAR
            """;
        await using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(27), Day(30), default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal([Day(27).AddHours(9), Day(28).AddHours(11), Day(29).AddHours(11)],
            calendar.Events.Select(item => item.Start));
        Assert.Equal(Day(29).AddHours(13), calendar.Events[2].End);
        Assert.All(calendar.Events, item => Assert.Equal("series", item.MeetingId));
        Assert.Equal(3, calendar.Events.DistinctBy(item => item.Id).Count());
    }

    [Theory]
    [InlineData("20270314T013000", "DURATION:PT2H", 2)]
    [InlineData("20270313T023000", "DURATION:P1DT2H", 26)]
    [InlineData("20270313T033000", "DURATION:P1DT2H", 25)]
    [InlineData("20270314T013000", "DTEND:20270314T033000", 1)]
    public async Task FloatingDurationsRespectDaylightSavingTransitions(string start, string end, int elapsedHours)
    {
        // Arrange
        var body = $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Taylor OS tests//Floating duration fixture//EN
            BEGIN:VEVENT
            UID:floating-duration
            DTSTART:{start}
            {end}
            END:VEVENT
            END:VCALENDAR
            """;
        await using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(13), Day(16), default);

        // Assert
        var calendar = Assert.Single(calendars);
        var item = Assert.Single(calendar.Events);
        Assert.True(item.IsFloating);
        var resolved = item.ResolveFloating(zone);
        Assert.Equal(TimeSpan.FromHours(elapsedHours), resolved.End - resolved.Start);
    }

    [Fact]
    public async Task ANotModifiedFeedReexpandsForTheNewWindowUsingBothValidators()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<(Uri? Address, string[] ETags, DateTimeOffset? Modified)>();
        var modified = Day(26);
        using var client = Client(request =>
        {
            requests.Add((request.RequestUri, [.. request.Headers.IfNoneMatch.Select(tag => tag.Tag)], request.Headers.IfModifiedSince));
            if (requests.Count == 1)
            {
                var ok = Response();
                ok.Headers.ETag = new("\"school\"");
                ok.Content.Headers.LastModified = modified;
                return ok;
            }
            return requests.Count == 2 ? new(HttpStatusCode.OK) { Content = new StringContent("not a calendar") }
                : new(HttpStatusCode.NotModified);
        });

        var account = await BindAsync(host, client);
        var feature = account.Features.Get<ICalendarReadFeature>()!;
        var first = Assert.Single(await feature.ReadCalendarsAsync(Day(27), Day(28), default));
        Assert.Contains(first.Events, item => item.Title == "Practice");
        var malformed = await Record.ExceptionAsync(() => feature.ReadCalendarsAsync(Day(28), Day(31), default));

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(30), Day(31), default);

        // Assert
        Assert.IsType<CalendarPayloadException>(malformed);
        Assert.Equal(3, requests.Count);
        Assert.All(requests, request => Assert.Equal(Link, request.Address?.AbsoluteUri));
        Assert.Empty(requests[0].ETags);
        Assert.All(requests.Skip(1), request =>
        {
            Assert.Equal("\"school\"", Assert.Single(request.ETags));
            Assert.Equal(modified, request.Modified);
        });
        var later = Assert.Single(calendars);
        Assert.Equal(["Moved practice", "Market"], later.Events.Select(e => e.Title));
    }

    [Theory]
    [InlineData("not a calendar")]
    [InlineData("BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nEND:VCALENDAR")]
    [InlineData("BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nWHAT??\nEND:VEVENT\nEND:VCALENDAR")]
    public async Task AMalformedFeedFailsWithoutLeakingTheInput(string body)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var account = await BindAsync(host, client);
        // Act
        var error = await Record.ExceptionAsync(() => account.Features.Get<ICalendarReadFeature>()!
            .ReadCalendarsAsync(Day(27), Day(28), default));

        // Assert
        var failure = Assert.IsType<CalendarPayloadException>(error);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("secret", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(body, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOversizedFeedFailsEvenWithoutContentLength()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[4 * 1024 * 1024 + 1]))
        });
        var account = await BindAsync(host, client);
        var feature = account.Features.Get<ICalendarReadFeature>()!;

        // Act & Assert
        await Assert.ThrowsAsync<CalendarPayloadException>(() => feature.ReadCalendarsAsync(Day(27), Day(28), default));
    }

    [Fact]
    public async Task VerifyingCalendarReadReturnsOnlyAnOpaqueIdAndThePublishedName()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>("ics"));
        using var client = Client(request =>
        {
            Assert.Equal(Link, request.RequestUri!.AbsoluteUri);
            Assert.Equal(new MediaTypeWithQualityHeaderValue("text/calendar"), Assert.Single(request.Headers.Accept));
            return Response();
        });

        // Act
        var profile = await provider.VerifyAsync(client, ConnectedAccountAccess.CalendarRead, default);

        // Assert
        Assert.NotNull(profile);
        Assert.Equal("School calendar", profile.DisplayName);
        Assert.Matches("^[A-F0-9]{64}$", profile.Id);
    }

    [Fact]
    public async Task VerifyingCalendarWriteDoesNotFetchTheFeed()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>("ics"));
        using var client = Client(_ => throw new InvalidOperationException("Unsupported access must not fetch."));

        // Act
        var profile = await provider.VerifyAsync(client, ConnectedAccountAccess.CalendarWrite, default);

        // Assert
        Assert.Null(profile);
    }

    [Fact]
    public async Task AWebcalLinkRewritesToHttpsWithoutPrintingTheCredential()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>("ics"));

        // Act
        var credential = provider.Validate(new Dictionary<string, string> { ["link"] = "webcal" + Link["https".Length..] });

        // Assert
        Assert.Equal(Link, credential?.Address.AbsoluteUri);
        Assert.DoesNotContain("secret", credential!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlainHttpLinkIsPassedToTheHostForDestinationValidation()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>("ics"));

        // Act
        var credential = provider.Validate(new Dictionary<string, string> { ["link"] = "http://calendar.lan/cal.ics" });

        // Assert
        Assert.Equal("http://calendar.lan/cal.ics", credential?.Address.AbsoluteUri);
    }

    private static ProviderAccountTestHost CreateHost() => new(tayOs =>
    {
        tayOs.Builder.Services.AddSingleton<TimeProvider>(new TestClock());
        tayOs.AddIcs();
    });

    private static Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, HttpClient client,
        bool ownRow = true, bool allowed = true) =>
        host.BindCredentialAsync("ics", new("school", "My school"), new(new(Link)), client,
            allowed ? ConnectedAccountAccess.CalendarRead : ConnectedAccountAccess.None, ownRow);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new(new ScriptedHttpHandler(send)) { BaseAddress = new(Link) };

    private static HttpResponseMessage Response() => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "School.ics")))
    };

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Day(28);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
