using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Ics.Tests;

[Trait("Category", "Unit")]
public sealed class IcsProviderTests
{
    private const string Link = "https://calendar.example.test/private/secret-path.ics?key=secret-query";
    private static DateTimeOffset Day(int day) => new(2027, 3, day, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExpandsExceptionsWithCalendarTimeZonesAndPreservesFloatingAndDateOnlyEvents()
    {
        using var host = CreateHost();
        using var client = Client(_ => Response());
        var feature = Assert.IsAssignableFrom<ICalendarReadFeature>((await BindAsync(host, client)).Features.Get<ICalendarReadFeature>());
        var calendar = Assert.Single(await feature.ReadCalendarsAsync(Day(28), Day(31).AddDays(3), default));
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
        var local = bell.ResolveFloating(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        Assert.Equal(Day(28).AddHours(12.75), local.Start.ToUniversalTime());
        Assert.Equal(TimeSpan.FromMinutes(15), local.End - local.Start);
        Assert.Equal(calendar.Events.Length, calendar.Events.DistinctBy(item => item.Id).Count());
        var earlier = Assert.Single(await feature.ReadCalendarsAsync(Day(27), Day(28), default));
        Assert.Equal(Day(27).AddHours(7.5), Assert.Single(earlier.Events, item => item.Title == "Practice").Start);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task BindsOnlyCalendarReadOnMatchingAllowedRow(bool ownRow, bool allowed, bool read)
    {
        using var host = CreateHost();
        using var client = Client(_ => throw new InvalidOperationException("Binding must not fetch."));
        var account = await BindAsync(host, client, ownRow, allowed);
        Assert.Equal(read, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
    }

    [Fact]
    public async Task RangeOverrideShiftsSubsequentInstancesButNotTheEarlierSlot()
    {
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
        using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        var calendar = Assert.Single(await feature.ReadCalendarsAsync(Day(27), Day(30), default));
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
    public async Task ResolvesFloatingDurationsAcrossDaylightSaving(string start, string end, int elapsedHours)
    {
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
        using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        var calendar = Assert.Single(await feature.ReadCalendarsAsync(Day(13), Day(16), default));
        var item = Assert.Single(calendar.Events);
        Assert.True(item.IsFloating);
        var resolved = item.ResolveFloating(TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
        Assert.Equal(TimeSpan.FromHours(elapsedHours), resolved.End - resolved.Start);
    }

    [Fact]
    public async Task UsesBothValidatorsAndReexpandsNotModifiedDataForNewWindows()
    {
        using var host = CreateHost();
        var requests = 0;
        var modified = Day(26);
        using var client = Client(request =>
        {
            Assert.Equal(Link, request.RequestUri!.AbsoluteUri);
            if (++requests == 1)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                var ok = Response();
                ok.Headers.ETag = new("\"school\"");
                ok.Content.Headers.LastModified = modified;
                return ok;
            }
            Assert.Equal("\"school\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Assert.Equal(modified, request.Headers.IfModifiedSince);
            return requests == 2 ? new(HttpStatusCode.OK) { Content = new StringContent("not a calendar") }
                : new(HttpStatusCode.NotModified);
        });

        var account = await BindAsync(host, client);
        var feature = account.Features.Get<ICalendarReadFeature>()!;
        var first = Assert.Single(await feature.ReadCalendarsAsync(Day(27), Day(28), default));
        Assert.Contains(first.Events, item => item.Title == "Practice");
        await Assert.ThrowsAsync<CalendarPayloadException>(() => feature.ReadCalendarsAsync(Day(28), Day(31), default));
        var later = Assert.Single(await feature.ReadCalendarsAsync(Day(30), Day(31), default));
        Assert.Equal(["Moved practice", "Market"], later.Events.Select(e => e.Title));
    }

    [Theory]
    [InlineData("not a calendar")]
    [InlineData("BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nEND:VCALENDAR")]
    [InlineData("BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nWHAT??\nEND:VEVENT\nEND:VCALENDAR")]
    public async Task RejectsMalformedResponsesWithoutLeakingInput(string body)
    {
        using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        var account = await BindAsync(host, client);
        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() => account.Features.Get<ICalendarReadFeature>()!
            .ReadCalendarsAsync(Day(27), Day(28), default));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(body, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsOversizedResponseEvenWithoutContentLength()
    {
        using var host = CreateHost();
        using var client = Client(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[4 * 1024 * 1024 + 1]))
        });
        var account = await BindAsync(host, client);
        await Assert.ThrowsAsync<CalendarPayloadException>(() => account.Features.Get<ICalendarReadFeature>()!
            .ReadCalendarsAsync(Day(27), Day(28), default));
    }

    [Fact]
    public async Task WebcalRewritesToHttpsAndVerificationReturnsOnlyOpaqueIdAndPublishedName()
    {
        using var host = CreateHost();
        var provider = Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>("ics"));
        var credential = provider.Validate(new Dictionary<string, string> { ["link"] = "webcal" + Link["https".Length..] });
        Assert.Equal(Link, credential?.Address.AbsoluteUri);
        Assert.DoesNotContain("secret", credential!.ToString(), StringComparison.Ordinal);
        Assert.Null(provider.Validate(new Dictionary<string, string> { ["link"] = "http://example.test/cal.ics" }));
        using var client = Client(request =>
        {
            Assert.Equal(Link, request.RequestUri!.AbsoluteUri);
            Assert.Equal(new MediaTypeWithQualityHeaderValue("text/calendar"), Assert.Single(request.Headers.Accept));
            return Response();
        });
        var profile = await provider.VerifyAsync(client, ConnectedAccountAccess.CalendarRead, default);
        Assert.NotNull(profile);
        Assert.Equal("School calendar", profile.DisplayName);
        Assert.Matches("^[A-F0-9]{64}$", profile.Id);
        Assert.Null(await provider.VerifyAsync(client, ConnectedAccountAccess.CalendarWrite, default));
    }

    private static IHost CreateHost()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<TimeProvider>(new TestClock());
        builder.TayOs.AddIcs();
        return builder.Build();
    }

    private static async Task<IConnectedAccount> BindAsync(IHost host, HttpClient client, bool ownRow = true, bool allowed = true)
    {
        // Match the same provider-private row boundary as the production chain.
        var type = typeof(IcsExtensions).Assembly.GetType("TayOs.Provider.Ics.IcsAccountRow", throwOnError: true)!;
        var row = ownRow ? Assert.IsAssignableFrom<CredentialAccountRow>(Activator.CreateInstance(type)) : new OtherRow();
        var context = new Context(host.Services, client, row, allowed);
        await host.Services.GetRequiredService<IFeatureChain<IAccountFeatureContext>>().AddFeaturesAsync(context, default);
        return context.Host;
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new(new StubHandler(send)) { BaseAddress = new(Link) };

    private static HttpResponseMessage Response() => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(typeof(IcsProviderTests).Assembly.GetManifestResourceStream(
            "TayOs.Provider.Ics.Tests.Fixtures.School.ics")!)
    };

    private sealed class Context(IServiceProvider services, HttpClient client, ProviderAccountRow row, bool allowed) : IAccountFeatureContext
    {
        public IConnectedAccount Host { get; } = new Account();
        public IServiceProvider Services => services;
        public ConnectedAccountAccess Access => allowed ? ConnectedAccountAccess.CalendarRead : ConnectedAccountAccess.None;
        public Guid Revision => Guid.Empty;
        public IAccessTokenSource Tokens => throw new InvalidOperationException("Credential accounts do not use OAuth.");
        public HttpClient Http => client;
        public bool IsCurrentClient => true;
        public bool Allows(Type feature) => allowed && feature == typeof(ICalendarReadFeature);
        public TRow? ProviderRow<TRow>() where TRow : class => row as TRow;
    }

    private sealed class Account : IConnectedAccount
    {
        public string Alias => "synthetic";
        public AccountProviderKind Provider => new("ics", "ICS calendar");
        public string DisplayName => "My school";
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed class OtherRow : CredentialAccountRow;
    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Day(28);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
