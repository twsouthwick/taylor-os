using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.CalDav.Tests;

[Trait("Category", "Unit")]
public sealed class CalDavProviderTests
{
    private const string Server = "https://dav.example.test/";
    private const string Family = "/calendars/taylor/family/";
    private const string Chores = "/calendars/taylor/tasks/";
    private static DateTimeOffset Day(int day) => new(2027, 3, day, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACalendarReadDiscoversTheHomeAndExpandsTheRecurringSeriesWithItsOverride()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal("Family", calendar.Name);
        Assert.Equal(["Standup", "Standup", "Dentist", "Moved standup"], calendar.Events.Select(item => item.Title));
        // Weekly at 09:00 New York: before daylight saving, after it, and the override moved to 11:00.
        Assert.Equal([Day(1).AddHours(14), Day(8).AddHours(14), Day(10).AddHours(18), Day(15).AddHours(15)],
            calendar.Events.Select(item => item.Start));
        Assert.All(calendar.Events.Take(2).Append(calendar.Events[3]), item => Assert.Equal("standup", item.MeetingId));
        Assert.Equal(4, calendar.Events.DistinctBy(item => item.Id).Count());

        var query = Assert.Single(server.Requests, request => request.Root == "calendar-query");
        Assert.Equal(("REPORT", Family, "1"), (query.Method, query.Path, query.Depth));
        Assert.Contains("start=\"20270227T000000Z\"", query.Body, StringComparison.Ordinal);
        Assert.Equal(["/", "/.well-known/caldav", "/principals/taylor/", "/calendars/taylor/"],
            server.Requests.Where(request => request.Method == "PROPFIND").Select(request => request.Path).Distinct());
        Assert.DoesNotContain(server.Requests, request => request.Path.Contains("tasks", StringComparison.Ordinal)
            || request.Path.Contains("inbox", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATaskReadIncludesServerTodosAndRecurringExceptions()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var account = await BindAsync(host, client, access: ConnectedAccountAccess.TasksRead);
        var feature = Assert.IsAssignableFrom<ITaskReadFeature>(account.Features.Get<ITaskReadFeature>());
        var list = Assert.Single(await feature.ListListsAsync(default));

        // Act
        var items = await feature.ListTasksAsync(list.Key, default);

        // Assert
        Assert.Equal("Chores", list.Name);
        Assert.Equal(account.Alias, list.Key.AccountAlias);
        Assert.Matches("^[A-F0-9]{64}$", list.Key.ListId);
        Assert.Equal(4, items.Count);
        var recurring = Assert.Single(items, item => item.Fields.Title == "Take the bins out");
        Assert.True(recurring.Fields.Due is DateDue { Date: var date } && date == new DateOnly(2027, 3, 8));
        Assert.Equal("Use the blue bin", recurring.Fields.Notes);
        Assert.Equal(2, recurring.Priority);
        Assert.False(recurring.IsCompleted);

        var moved = Assert.Single(items, item => item.Fields.Title == "Take the bins out early");
        Assert.True(moved.Fields.Due is TimedDue { At: var at } && at == Day(14).AddHours(20));
        Assert.True(moved.IsCompleted);
        Assert.NotEqual(recurring.Key, moved.Key);
        Assert.Equal("\"chores-1\"", moved.Version);

        var done = Assert.Single(items, item => item.Fields.Title == "Water plants");
        Assert.True(done.IsCompleted);
        Assert.Null(done.Fields.Due);
        Assert.Null(done.Priority);
        Assert.Matches("^[A-F0-9]{64}$", done.Version);
        Assert.False(Assert.Single(items, item => item.Fields.Title == "Buy seeds").IsCompleted);
        Assert.All(items, item => Assert.Equal(list.Key, item.Key.List));

        var query = Assert.Single(server.Requests, request => request.Method == "REPORT");
        Assert.Equal((Chores, "1", "calendar-query"), (query.Path, query.Depth, query.Root));
        Assert.Contains("name=\"VTODO\"", query.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("time-range", query.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("expand", query.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Requests, request => request.Path == Family);
    }

    [Theory]
    [InlineData(ConnectedAccountAccess.CalendarRead)]
    [InlineData(ConnectedAccountAccess.TasksRead)]
    [InlineData(ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.TasksRead)]
    public async Task VerificationReturnsTheSameOpaqueProfileForEveryReadGrant(ConnectedAccountAccess access)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = new FakeCalDavServer().Client();
        var provider = CredentialProvider(host);
        var taskProfile = await provider.VerifyAsync(client, ConnectedAccountAccess.TasksRead, default);

        // Act
        var profile = await provider.VerifyAsync(client, access, default);

        // Assert
        Assert.NotNull(profile);
        Assert.Equal(taskProfile, profile);
        Assert.Equal("Taylor", profile.DisplayName);
        Assert.Matches("^[A-F0-9]{64}$", profile.Id);
    }

    [Fact]
    public async Task VerificationRejectsWriteAccessWithoutContactingTheServer()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var provider = CredentialProvider(host);

        // Act
        var profile = await provider.VerifyAsync(client, ConnectedAccountAccess.TasksWrite, default);

        // Assert
        Assert.Null(profile);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TaskAccessCanBeVerifiedWithoutAnyTodoCollections()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = new FakeCalDavServer { ExposesTaskLists = false }.Client();
        var provider = CredentialProvider(host);

        // Act
        var profile = await provider.VerifyAsync(client, ConnectedAccountAccess.TasksRead, default);

        // Assert
        Assert.NotNull(profile);
    }

    [Fact]
    public async Task AServerWithoutTodoCollectionsListsNoTasks()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { ExposesTaskLists = false };
        using var client = server.Client();
        var account = await BindAsync(host, client, access: ConnectedAccountAccess.TasksRead);
        var feature = Assert.IsAssignableFrom<ITaskReadFeature>(account.Features.Get<ITaskReadFeature>());

        // Act
        var lists = await feature.ListListsAsync(default);

        // Assert
        Assert.Empty(lists);
        Assert.DoesNotContain(server.Requests, request => request.Method == "REPORT");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListReadWillNotSendAReportForAnotherAccountOrAMissingCollection(bool ownAccount)
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { ExposesTaskLists = false };
        using var client = server.Client();
        var account = await BindAsync(host, client, access: ConnectedAccountAccess.TasksRead);
        var feature = Assert.IsAssignableFrom<ITaskReadFeature>(account.Features.Get<ITaskReadFeature>());
        var key = new TaskListKey(ownAccount ? account.Alias : "other", Chores);
        Assert.Empty(await feature.ListListsAsync(default));
        server.Requests.Clear();

        // Act
        var failure = await Record.ExceptionAsync(() => feature.ListTasksAsync(key, default));

        // Assert
        if (ownAccount)
            Assert.Equal(AccountProviderFailure.NotFound, Assert.IsType<AccountProviderException>(failure).Failure);
        else
            Assert.IsType<UnauthorizedAccessException>(failure);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ExplicitAndDurationDueDatesUseTheEmbeddedTimeZone()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        server.TaskObjects.Clear();
        server.TaskObjects["timed.ics"] = (null, Todo("timed", "File report", """
            DTSTART;TZID=Custom/Office:20270313T120000
            DURATION:P1DT2H
            """, OfficeZone));
        server.TaskObjects["explicit.ics"] = (null, Todo("explicit", "Pay invoice", "DUE;TZID=Custom/Office:20270313T120000", OfficeZone));
        server.TaskObjects["date.ics"] = (null, Todo("date", "Renew pass", "DTSTART;VALUE=DATE:20270313\nDURATION:P2D"));
        using var client = server.Client();
        var account = await BindAsync(host, client, access: ConnectedAccountAccess.TasksRead);
        var feature = Assert.IsAssignableFrom<ITaskReadFeature>(account.Features.Get<ITaskReadFeature>());
        var list = Assert.Single(await feature.ListListsAsync(default));

        // Act
        var tasks = await feature.ListTasksAsync(list.Key, default);

        // Assert
        var items = tasks.ToDictionary(item => item.Fields.Title);
        Assert.True(items["File report"].Fields.Due is TimedDue { At: var derived } && derived == Day(14).AddHours(18));
        Assert.True(items["Pay invoice"].Fields.Due is TimedDue { At: var explicitDue } && explicitDue == Day(13).AddHours(17));
        Assert.True(items["Renew pass"].Fields.Due is DateDue { Date: var date } && date == new DateOnly(2027, 3, 15));
    }

    [Fact]
    public async Task ACachedWindowWithAnUnchangedSyncTokenNeedsNoReport()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.Requests.Clear();

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(2), Day(19), default);

        // Assert
        Assert.Equal(3, Assert.Single(calendars).Events.Length);
        Assert.DoesNotContain(server.Requests, request => request.Method == "REPORT");
    }

    [Fact]
    public async Task ANewSyncTokenReadsOnlyAddedAndChangedEvents()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.AddLunchAndRemoveDentist();
        server.Requests.Clear();

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        // Assert
        var synced = Assert.Single(calendars);
        Assert.Equal(["Standup", "Standup", "Lunch", "Moved standup"], synced.Events.Select(item => item.Title));
        Assert.Equal(["sync-collection", "calendar-multiget"], server.Requests.Where(request => request.Method == "REPORT")
            .Select(request => request.Root));
        Assert.Contains("<D:sync-token>token-1</D:sync-token>", server.Requests.First(request => request.Root == "sync-collection").Body,
            StringComparison.Ordinal);
        Assert.Contains("lunch.ics", server.Requests.Single(request => request.Root == "calendar-multiget").Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInvalidatedSyncTokenFallsBackToAFullRead()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.AddLunchAndRemoveDentist();
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.SyncToken = "token-3";
        server.Objects.Remove("/calendars/taylor/family/lunch.ics");
        server.Requests.Clear();

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        // Assert
        Assert.Equal(["Standup", "Standup", "Moved standup"], Assert.Single(calendars).Events.Select(item => item.Title));
        Assert.Equal(["sync-collection", "calendar-query"], server.Requests.Where(request => request.Method == "REPORT")
            .Select(request => request.Root));
    }

    [Fact]
    public async Task AWiderWindowNeedsAFullReadEvenWhenTheSyncTokenIsUnchanged()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.Requests.Clear();

        // Act
        await feature.ReadCalendarsAsync(Day(1), Day(25), default);

        // Assert
        Assert.Equal(["calendar-query"], server.Requests.Where(request => request.Method == "REPORT").Select(request => request.Root));
    }

    [Fact]
    public async Task IncompleteMultigetFallsBackToAFullReadInsteadOfCachingTheNewToken()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        const string lunch = "/calendars/taylor/family/lunch.ics";
        server.SyncToken = "token-2";
        server.Objects[lunch] = ("\"lunch-1\"", Single("lunch", "Lunch", "20270311T170000Z"));
        server.Changes["token-1"] = ([lunch], []);
        server.OmitFromMultiget = lunch;
        server.Requests.Clear();

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Contains(calendar.Events, item => item.Title == "Lunch");
        Assert.Equal(["sync-collection", "calendar-multiget", "calendar-query"], server.Requests
            .Where(request => request.Method == "REPORT").Select(request => request.Root));
    }

    [Fact]
    public async Task EventsWithTheSameEmbeddedTimeZoneExpandAtTheSameInstant()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer();
        server.Objects.Clear();
        for (var i = 0; i < 600; i++)
            server.Objects[$"/calendars/taylor/family/{i}.ics"] = ($"\"{i}\"", Standup.Replace("UID:standup", $"UID:standup-{i}",
                StringComparison.Ordinal).Replace("RRULE:FREQ=WEEKLY;COUNT=5\n", "", StringComparison.Ordinal));
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var calendars = await feature.ReadCalendarsAsync(Day(1), Day(2), default);

        // Assert
        var calendar = Assert.Single(calendars);
        Assert.Equal(600, calendar.Events.Length);
        Assert.All(calendar.Events, item => Assert.Equal(Day(1).AddHours(14), item.Start));
    }

    [Theory]
    [InlineData("ctag-1", false)]
    [InlineData("ctag-2", true)]
    public async Task WithoutASyncTokenTheCTagDeterminesIfAReportIsNeeded(string ctag, bool needsReport)
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { SyncToken = null };
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);
        server.CTag = ctag;
        server.Requests.Clear();

        // Act
        await feature.ReadCalendarsAsync(Day(1), Day(20), default);

        // Assert
        Assert.Equal(needsReport ? ["calendar-query"] : Array.Empty<string>(),
            server.Requests.Where(request => request.Method == "REPORT").Select(request => request.Root));
    }

    [Fact]
    public async Task ACalendarReadWithRejectedCredentialsNeedsReconnect()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { Reject = true };
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;

        // Act
        var error = await Record.ExceptionAsync(() => feature.ReadCalendarsAsync(Day(1), Day(20), default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(error).Failure);
    }

    [Fact]
    public async Task VerificationWithRejectedCredentialsNeedsReconnect()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = new FakeCalDavServer { Reject = true }.Client();
        var provider = CredentialProvider(host);

        // Act
        var rejected = await Record.ExceptionAsync(
            () => provider.VerifyAsync(client, ConnectedAccountAccess.CalendarRead, default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(rejected).Failure);
    }

    [Theory]
    [InlineData(false, ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.TasksRead, false, false)]
    [InlineData(true, ConnectedAccountAccess.None, false, false)]
    [InlineData(true, ConnectedAccountAccess.CalendarRead, true, false)]
    [InlineData(true, ConnectedAccountAccess.TasksRead, false, true)]
    [InlineData(true, ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.TasksRead, true, true)]
    public async Task AGrantForThisProviderBindsOnlyTheSelectedReadFeatures(bool ownRow, ConnectedAccountAccess access, bool calendars, bool tasks)
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { Reject = true };
        using var client = server.Client();

        // Act
        var account = await BindAsync(host, client, ownRow, access);

        // Assert
        Assert.Equal(access, account.Access);
        Assert.Equal(calendars, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
        Assert.Equal(tasks, account.Features.Get<ITaskReadFeature>() is not null);
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("caldav.example.test/dav/", "https://caldav.example.test/dav/")]
    [InlineData("http://calendar.lan/dav/", "http://calendar.lan/dav/")]
    public async Task AValidServerGetsBasicAuthorizationWithoutPrintingTheCredential(string server, string expectedAddress)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = CredentialProvider(host);

        // Act
        var credential = provider.Validate(Fields(server, "taylor@example.test", "app-secret"));

        // Assert
        Assert.Equal(expectedAddress, credential?.Address.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("taylor@example.test:app-secret")),
            credential!.Authorization);
        Assert.DoesNotContain("secret", credential.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://caldav.example.test/", "taylor", "secret")]
    [InlineData("https://user@caldav.example.test/", "taylor", "secret")]
    [InlineData("https://caldav.example.test/", "tay:lor", "secret")]
    [InlineData("https://caldav.example.test/", "taylor", "")]
    public async Task AnInvalidServerOrLoginDoesNotProduceACredential(string server, string username, string password)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = CredentialProvider(host);

        // Act
        var credential = provider.Validate(Fields(server, username, password));

        // Assert
        Assert.Null(credential);
    }

    [Fact]
    public async Task AMalformedMultistatusFailsWithoutLeakingTheResponse()
    {
        // Arrange
        await using var host = CreateHost();
        var server = new FakeCalDavServer { QueryBody = "<!DOCTYPE x [<!ENTITY a \"secret\">]><D:multistatus xmlns:D=\"DAV:\">&a;</D:multistatus>" };
        using var client = server.Client();
        var feature = (await BindAsync(host, client)).Features.Get<ICalendarReadFeature>()!;
        // Act
        var error = await Record.ExceptionAsync(() => feature.ReadCalendarsAsync(Day(1), Day(20), default));

        // Assert
        var failure = Assert.IsType<CalendarPayloadException>(error);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("secret", failure.ToString(), StringComparison.Ordinal);
    }

    private static Dictionary<string, string> Fields(string server, string username, string password) =>
        new() { ["server"] = server, ["username"] = username, ["password"] = password };

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddCalDav());

    private static ICredentialAccountProvider CredentialProvider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountProvider>(host.Services.GetRequiredKeyedService<IAccountProvider>("caldav"));

    private static Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, HttpClient client, bool ownRow = true,
        ConnectedAccountAccess access = ConnectedAccountAccess.CalendarRead) =>
        host.BindCredentialAsync("caldav", new("family", "Family"),
            Assert.IsType<ServerAccountCredential>(CredentialProvider(host).Validate(Fields(Server, "synthetic", "test-password"))),
            client, access, ownRow);

    private static string Single(string uid, string title, string start) => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Taylor OS tests//CalDAV fixture//EN
        BEGIN:VEVENT
        UID:{uid}
        DTSTAMP:20270101T000000Z
        DTSTART:{start}
        DURATION:PT1H
        SUMMARY:{title}
        END:VEVENT
        END:VCALENDAR
        """;

    private const string Standup = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Taylor OS tests//CalDAV fixture//EN
        BEGIN:VTIMEZONE
        TZID:America/New_York
        BEGIN:DAYLIGHT
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        DTSTART:20070311T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        TZNAME:EDT
        END:DAYLIGHT
        BEGIN:STANDARD
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        DTSTART:20071104T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        TZNAME:EST
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:standup
        DTSTAMP:20270101T000000Z
        DTSTART;TZID=America/New_York:20270301T090000
        DTEND;TZID=America/New_York:20270301T093000
        RRULE:FREQ=WEEKLY;COUNT=5
        SUMMARY:Standup
        END:VEVENT
        BEGIN:VEVENT
        UID:standup
        DTSTAMP:20270101T000000Z
        RECURRENCE-ID;TZID=America/New_York:20270315T090000
        DTSTART;TZID=America/New_York:20270315T110000
        DTEND;TZID=America/New_York:20270315T113000
        SUMMARY:Moved standup
        END:VEVENT
        END:VCALENDAR
        """;

    private sealed record Request(string Method, string Path, string? Depth, string Body, string? Root);

    private const string RecurringTodo = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Taylor OS tests//CalDAV fixture//EN
        BEGIN:VTODO
        UID:take-out-bins
        DTSTAMP:20270101T000000Z
        DTSTART;VALUE=DATE:20270308
        DUE;VALUE=DATE:20270308
        RRULE:FREQ=WEEKLY
        SUMMARY:Take the bins out
        DESCRIPTION:Use the blue bin
        PRIORITY:2
        STATUS:NEEDS-ACTION
        END:VTODO
        BEGIN:VTODO
        UID:take-out-bins
        DTSTAMP:20270101T000000Z
        RECURRENCE-ID;VALUE=DATE:20270315
        DUE;TZID=America/New_York:20270314T160000
        SUMMARY:Take the bins out early
        STATUS:COMPLETED
        END:VTODO
        END:VCALENDAR
        """;

    private const string OfficeZone = """
        BEGIN:VTIMEZONE
        TZID:Custom/Office
        BEGIN:DAYLIGHT
        DTSTART:20260308T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        END:DAYLIGHT
        BEGIN:STANDARD
        DTSTART:20261101T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        END:STANDARD
        END:VTIMEZONE
        """;

    private static string Todo(string uid, string title, string properties, string zone = "") => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Taylor OS tests//CalDAV fixture//EN
        {zone}
        BEGIN:VTODO
        UID:{uid}
        DTSTAMP:20270101T000000Z
        SUMMARY:{title}
        {properties}
        END:VTODO
        END:VCALENDAR
        """;

    /// <summary>A synthetic CalDAV server: one principal with an event calendar, a to-do list and a scheduling inbox.</summary>
    private sealed class FakeCalDavServer
    {
        private static readonly XNamespace D = "DAV:";
        private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
        private static readonly XNamespace CS = "http://calendarserver.org/ns/";

        public List<Request> Requests { get; } = [];
        public Dictionary<string, (string ETag, string Data)> Objects { get; } = new()
        {
            ["/calendars/taylor/family/standup.ics"] = ("\"standup-1\"", Standup),
            ["/calendars/taylor/family/dentist.ics"] = ("\"dentist-1\"", Single("dentist", "Dentist", "20270310T180000Z"))
        };
        public Dictionary<string, (string? ETag, string Data)> TaskObjects { get; } = new()
        {
            ["bins.ics"] = ("\"chores-1\"", RecurringTodo),
            ["water.ics"] = (null, Todo("water", "Water plants", "COMPLETED:20270308T120000Z")),
            ["seeds.ics"] = (null, Todo("seeds", "Buy seeds", "STATUS:IN-PROCESS"))
        };
        public Dictionary<string, (string[] Changed, string[] Deleted)> Changes { get; } = [];
        public string? SyncToken { get; set; } = "token-1";
        public string CTag { get; set; } = "ctag-1";
        public bool Reject { get; init; }
        public bool ExposesTaskLists { get; init; } = true;
        public string? OmitFromMultiget { get; set; }
        public string? QueryBody { get; init; }

        public HttpClient Client() => new(new ScriptedHttpHandler(RespondAsync)) { BaseAddress = new(Server) };

        public void AddLunchAndRemoveDentist()
        {
            const string lunch = "/calendars/taylor/family/lunch.ics";
            const string dentist = "/calendars/taylor/family/dentist.ics";
            SyncToken = "token-2";
            Objects.Remove(dentist);
            Objects[lunch] = ("\"lunch-1\"", Single("lunch", "Lunch", "20270311T170000Z"));
            Changes["token-1"] = ([lunch], [dentist]);
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var root = body.Length == 0 ? null : XDocument.Parse(body).Root!.Name.LocalName;
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(new(request.Method.Method, path, request.Headers.TryGetValues("Depth", out var depth) ? depth.Single() : null,
                body, root));
            if (Reject)
                return new(HttpStatusCode.Unauthorized);

            return (request.Method.Method, path, root) switch
            {
                ("PROPFIND", "/.well-known/caldav", _) => Multistatus(Response(path,
                    new XElement(D + "current-user-principal", new XElement(D + "href", "/principals/taylor/")))),
                ("PROPFIND", "/principals/taylor/", _) => Multistatus(Response(path,
                    new XElement(C + "calendar-home-set", new XElement(D + "href", "https://dav.example.test/calendars/taylor/")),
                    new XElement(D + "displayname", "Taylor"))),
                ("PROPFIND", "/calendars/taylor/", _) => Multistatus(
                    Response(path, new XElement(D + "resourcetype", new XElement(D + "collection"))),
                    Response(Family, new XElement(D + "resourcetype", new XElement(D + "collection"), new XElement(C + "calendar")),
                        new XElement(D + "displayname", "Family"), Components("VEVENT"), new XElement(CS + "getctag", CTag),
                        SyncToken is null ? null : new XElement(D + "sync-token", SyncToken)),
                    Response("/calendars/taylor/inbox/", new XElement(D + "resourcetype", new XElement(D + "collection"),
                        new XElement(C + "schedule-inbox"))),
                    ExposesTaskLists ? Response(Chores, new XElement(D + "resourcetype", new XElement(D + "collection"),
                        new XElement(C + "calendar")), new XElement(D + "displayname", "Chores"), Components("VTODO")) : null),
                ("REPORT", Chores, "calendar-query") => Multistatus([.. TaskObjects.Select(pair => Response(Chores + pair.Key,
                    pair.Value.ETag is { } etag ? new XElement(D + "getetag", etag) : null,
                    new XElement(C + "calendar-data", pair.Value.Data)))]),
                ("REPORT", Family, "calendar-query") when QueryBody is not null => new(HttpStatusCode.MultiStatus)
                {
                    Content = new StringContent(QueryBody, Encoding.UTF8, "application/xml")
                },
                ("REPORT", Family, "calendar-query") => Multistatus([.. Objects.Select(pair => Item(pair.Key))]),
                ("REPORT", Family, "calendar-multiget") => Multistatus([.. XDocument.Parse(body).Root!.Elements(D + "href")
                    .Where(href => href.Value != OmitFromMultiget).Select(href => Objects.ContainsKey(href.Value) ? Item(href.Value) : Missing(href.Value))]),
                ("REPORT", Family, "sync-collection") => Sync(XDocument.Parse(body).Root!.Element(D + "sync-token")!.Value),
                ("PROPFIND", "/", _) => new(HttpStatusCode.NotImplemented),
                _ => new(HttpStatusCode.MethodNotAllowed)
            };
        }

        private HttpResponseMessage Sync(string token)
        {
            if (!Changes.TryGetValue(token, out var changes))
            {
                return new(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(new XElement(D + "error", new XElement(D + "valid-sync-token")).ToString())
                };
            }
            return Multistatus([
                .. changes.Changed.Select(href => Response(href, new XElement(D + "getetag", Objects[href].ETag))),
                .. changes.Deleted.Select(Missing),
                new XElement(D + "sync-token", SyncToken)]);
        }

        private XElement Item(string href) => Response(href, new XElement(D + "getetag", Objects[href].ETag),
            new XElement(C + "calendar-data", Objects[href].Data));

        private static XElement Missing(string href) =>
            new(D + "response", new XElement(D + "href", href), new XElement(D + "status", "HTTP/1.1 404 Not Found"));

        private static XElement Components(params string[] names) =>
            new(C + "supported-calendar-component-set", names.Select(name => new XElement(C + "comp", new XAttribute("name", name))));

        private static XElement Response(string href, params XElement?[] properties) =>
            new(D + "response", new XElement(D + "href", href),
                new XElement(D + "propstat", new XElement(D + "prop", properties), new XElement(D + "status", "HTTP/1.1 200 OK")),
                new XElement(D + "propstat", new XElement(D + "prop", new XElement(D + "owner")),
                    new XElement(D + "status", "HTTP/1.1 404 Not Found")));

        private static HttpResponseMessage Multistatus(params XElement?[] responses) => new(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(new XDocument(new XElement(D + "multistatus", new XAttribute(XNamespace.Xmlns + "D", D),
                new XAttribute(XNamespace.Xmlns + "C", C), responses)).ToString(), Encoding.UTF8, "application/xml")
        };
    }
}
