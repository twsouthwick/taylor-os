using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Calendar;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Calendar;

[Trait("Category", "Unit")]
public sealed class CalendarTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 11, 10, 30, 0, TimeSpan.Zero);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly ICalendarPaneSource _source = Substitute.For<ICalendarPaneSource>();
    private readonly IPaneFailures _failures = Substitute.For<IPaneFailures>();
    private readonly IAgentOrchestratorService _orchestrator = Substitute.For<IAgentOrchestratorService>();
    private BunitJSModuleInterop? _module;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResettingTheDisplayTimeZoneReturnsCalendarEventsToDeviceTime(bool floating)
    {
        // Arrange
        var review = Event("Review", 0, 1) with { IsFloating = floating };
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { Account("work", "Work", "primary", review) });
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var preferences = Substitute.For<IUserDisplayPreferences>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(new DisplayPreferences("sage", zone));
        await using var ui = CreateContext(narrow: true);
        ui.Services.AddSingleton(preferences);
        var tab = Render(ui);
        var localTime = (floating ? review.Start : TimeZoneInfo.ConvertTime(review.Start, zone)).ToString("t");
        tab.WaitForAssertion(() => Assert.Contains(localTime, tab.Find(".timed .slot button").GetAttribute("aria-label")));
        await tab.Find(".timed .slot button").ClickAsync(new());
        Assert.Contains(localTime, tab.Find("#calendar-event-detail").TextContent);
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(new DisplayPreferences("sage", null));

        // Act
        changes.Publish(_owner, IUserDisplayPreferences.Changed);

        // Assert
        tab.WaitForAssertion(() => Assert.Contains($"{review.Start:t}", tab.Find(".timed .slot button").GetAttribute("aria-label")));
        Assert.Equal($"{review.Start:t} – {review.End:t} (UTC)", tab.Find("#calendar-event-detail dd").TextContent);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Fact]
    public async Task ShowsAllDayAndMultiDayEntriesInEachDayAndKeepsOverlapsReadable()
    {
        var allDay = Event("Conference", -24, 48) with
        {
            AllDayStart = new(2026, 3, 10), AllDayEnd = new(2026, 3, 13)
        };
        var overnight = Event("On call", -12, 8);
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary", allDay, overnight, Event("Planning", -.5, .5) with { Location = "Room 4" },
                Event("Pairing", -.25, 1), Event("Cancelled", 1, 2) with { IsCancelled = true })
        });
        var preview = new WorkItemProgress("preview", "Calendar", "Review Outlook calendar import",
            WorkItemStatus.Completed, 100, "Ready", Now, [], [], CalendarJobKinds.PreviewCalendarChanges);
        await using var ui = CreateContext();
        var tab = Render(ui, [preview]);

        Assert.Equal(7, tab.FindAll(".calendar-day").Count);
        Assert.Equal(3, tab.FindAll(".all-day button").Count(e => e.TextContent.Contains("Conference")));
        Assert.Equal(2, tab.FindAll(".all-day button").Count(e => e.TextContent.Contains("On call")));
        var today = tab.Find("[data-today=true]");
        var overnightTime = $"{overnight.Start:MMM d}, {overnight.Start:t} – {overnight.End:MMM d}, {overnight.End:t}";
        var onCall = today.QuerySelectorAll(".all-day button").Single(e => e.TextContent.Contains("On call"));
        Assert.Contains(overnightTime, onCall.TextContent);
        Assert.Contains(overnightTime, onCall.GetAttribute("aria-label"));
        await onCall.ClickAsync(new());
        Assert.Contains(overnightTime, tab.Find("#calendar-event-detail").TextContent);
        Assert.DoesNotContain("Location", tab.Find("#calendar-event-detail").TextContent);
        Assert.Equal(["Planning", "Pairing"], today.QuerySelectorAll(".timed button strong").Select(e => e.TextContent));
        Assert.Contains("Now", today.QuerySelector(".calendar-now")!.TextContent);
        Assert.DoesNotContain("Cancelled", tab.Markup);
        Assert.DoesNotContain("Preview changes", tab.Markup);
        Assert.DoesNotContain("Review Outlook calendar import", tab.Markup);
        Assert.DoesNotContain("Cancel operation", tab.Markup);
        var planning = today.QuerySelector(".timed button")!;
        Assert.Matches("Planning, .+ – .+, primary, Work", planning.GetAttribute("aria-label")!);
        await planning.ClickAsync(new());
        Assert.Contains("Busy", tab.Find("#calendar-event-detail").TextContent);
        Assert.Contains("LocationRoom 4", tab.Find("#calendar-event-detail").TextContent);
        Assert.Contains("primary · Work", tab.Find("#calendar-event-detail").TextContent);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Fact]
    public async Task PlacesTimedEventsOnAnHourGridWithOverlapsSideBySide()
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary",
                Event("Review", -1.5, 0), Event("Sync", -1, .5), Event("Lunch", .5, 1.5),
                Event("Check-in", 2, 2.1), Event("Call", 2.25, 3), Event("Late", 13, 13.5))
        });
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);

        Assert.Equal(Enumerable.Range(1, 23).Select(hour => new TimeOnly(hour, 0).ToString("t")),
            tab.FindAll(".calendar-gutter .hours span").Select(e => e.TextContent));
        var slots = tab.FindAll(".timed .slot").ToDictionary(e => e.QuerySelector("strong")!.TextContent, e => e.GetAttribute("style"));
        // 9:00–10:30 and 9:30–11:00 overlap; 11:00 starts a new cluster as both end.
        Assert.Equal("--start: 540; --length: 90; --column: 0; --columns: 2", slots["Review"]);
        Assert.Equal("--start: 570; --length: 90; --column: 1; --columns: 2", slots["Sync"]);
        Assert.Equal("--start: 660; --length: 60; --column: 0; --columns: 1", slots["Lunch"]);
        // A 6-minute event takes half an hour of space, so the 12:45 event sits beside it.
        Assert.Equal("--start: 750; --length: 6; --column: 0; --columns: 2", slots["Check-in"]);
        Assert.Equal("--start: 765; --length: 45; --column: 1; --columns: 2", slots["Call"]);
        Assert.Equal("--start: 1410; --length: 30; --column: 0; --columns: 1", slots["Late"]);
        Assert.Equal("true", tab.FindAll(".slot").Single(e => e.TextContent.Contains("Check-in")).GetAttribute("data-short"));
        Assert.Null(tab.FindAll(".slot").Single(e => e.TextContent.Contains("Call")).GetAttribute("data-short"));
        Assert.Equal("--start: 630", tab.Find(".calendar-now").GetAttribute("style"));

        var review = tab.FindAll(".slot button").Single(e => e.TextContent.Contains("Review"));
        Assert.Equal("calendar-event-detail", review.GetAttribute("commandfor"));
        Assert.Matches("Review, .+ – .+, primary, Work", review.GetAttribute("aria-label")!);
        await review.ClickAsync(new());
        Assert.Contains("Review", tab.Find("#calendar-event-detail h3").TextContent);
        var header = tab.Find("#calendar-event-detail .detail-header");
        Assert.Equal(["H3", "BUTTON"], header.Children.Select(e => e.TagName));
        Assert.Equal("Close event details", header.QuerySelector("button")!.GetAttribute("aria-label"));
        Assert.Equal("Busy", tab.FindAll("#calendar-event-detail dd")[^1].TextContent);
    }

    [Theory]
    [InlineData(10.5, 570)]
    [InlineData(20, 1140)]
    [InlineData(.5, 0)]
    public async Task OpensAnHourBeforeNowOnTodayThenAtTheFirstEventOrTheWorkingDay(double hour, int minutes)
    {
        var tomorrow = new DateTimeOffset(Now.Date, TimeSpan.Zero).AddDays(1);
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary", new CalendarEvent("late", null, "Late", tomorrow.AddDays(1).AddHours(14),
                tomorrow.AddDays(1).AddHours(15), null, null, "busy", "accepted", false))
        });
        await using var ui = CreateContext(narrow: true);
        ((FakeTimeProvider)ui.Services.GetRequiredService<TimeProvider>()).SetUtcNow(tomorrow.AddHours(hour));
        var tab = Render(ui);
        var module = _module!;
        Assert.Equal(minutes, module.Invocations["layout"][^1].Arguments[2]);

        tab.Find("[aria-label='Next day']").Click();
        Assert.Equal(14 * 60, module.Invocations["layout"][^1].Arguments[2]);
        tab.Find("[aria-label='Next day']").Click();
        Assert.Equal(480, module.Invocations["layout"][^1].Arguments[2]);
        tab.Render(parameters => parameters.Add(c => c.Context, View()));
        Assert.Null(module.Invocations["layout"][^1].Arguments[2]);
    }

    [Fact]
    public async Task CalendarDrawerLetsReadersSelectCalendarsWithoutLeavingDateNavigation()
    {
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        work.Excluded.Add("primary");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            work, Account("other", "Personal", "primary", Event("Personal event", 0, 1))
        });
        await using var ui = CreateContext();
        PaneDestination? selected = null;
        var navigation = new PaneNavigation(new("calendar"),
            EventCallback.Factory.Create<PaneDestination>(this, destination => selected = destination));
        var tab = ui.Render<CalendarTab>(p => p.AddCascadingValue(navigation).Add(c => c.Context, View()));

        Assert.Equal(["Work", "Personal"], tab.FindAll(".desktop-drawer h4").Select(e => e.TextContent));
        var choices = tab.FindAll(".desktop-drawer input[type=checkbox]");
        Assert.Equal(2, choices.Count);
        Assert.False(tab.Find("section[aria-label='Work'] input[type=checkbox]").HasAttribute("checked"));
        Assert.True(tab.Find("section[aria-label='Personal'] input[type=checkbox]").HasAttribute("checked"));
        Assert.DoesNotContain("Work event", tab.Markup);
        Assert.Contains("Personal event", tab.Markup);
        Assert.Contains("Previous week", tab.Markup);
        Assert.Contains("Next week", tab.Markup);
        Assert.Equal(tab.Find(".desktop-drawer section[aria-label='Personal'] .calendar-swatch").GetAttribute("data-color"),
            tab.Find(".event-card").GetAttribute("data-color"));
        Assert.Null(selected);
        _source.SetIncludedAsync("outlook", "primary", true, Arg.Any<CancellationToken>())
            .Returns(_ => { work.Excluded.Remove("primary"); return Task.FromResult(true); });
        await tab.Find("section[aria-label='Work'] input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        await _source.Received(1).SetIncludedAsync("outlook", "primary", true, Arg.Any<CancellationToken>());
        Assert.Contains("Work event", tab.Markup);
    }

    [Fact]
    public async Task FailedCalendarSelectionRestoresTheSavedChoiceAndExplainsTheFailure()
    {
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { work });
        _source.SetIncludedAsync("outlook", "primary", false, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        await using var ui = CreateContext();
        var tab = Render(ui);
        var checkbox = tab.Find("section[aria-label='Work'] input[type=checkbox]");

        Assert.True(checkbox.HasAttribute("checked"));
        await checkbox.ChangeAsync(new ChangeEventArgs { Value = false });

        Assert.True(tab.Find("section[aria-label='Work'] input[type=checkbox]").HasAttribute("checked"));
        Assert.Contains("couldn't be changed", tab.Find(".desktop-drawer [role=alert]").TextContent);
        Assert.Contains("Work event", tab.Markup);
    }

    [Fact]
    public async Task DeselectingACalendarClosesItsOpenEventDetails()
    {
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            work, Account("other", "Personal", "primary", Event("Personal event", 0, 1))
        });
        await using var ui = CreateContext();
        var tab = Render(ui);
        await tab.InvokeAsync(() => tab.FindAll(".event-card").Single(e => e.TextContent.Contains("Work event")).Click());
        Assert.Contains("Work event", tab.Find("#calendar-event-detail").TextContent);

        work.Excluded.Add("primary");
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();
        await tab.InvokeAsync(() => changes.Publish(_owner, CalendarChangeTopics.Calendar("outlook")));

        tab.WaitForAssertion(() => Assert.DoesNotContain("Work event", tab.Markup));
        Assert.Contains("Personal event", tab.Markup);
    }

    [Fact]
    public async Task NoSelectedCalendarsShowsAnEmptyStateWithoutAShortcut()
    {
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        work.Excluded.Add("primary");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { work });
        await using var ui = CreateContext();
        PaneDestination? selected = null;
        var navigation = new PaneNavigation(new("calendar"),
            EventCallback.Factory.Create<PaneDestination>(this, destination => selected = destination));
        var tab = ui.Render<CalendarTab>(p => p.AddCascadingValue(navigation).Add(c => c.Context, View()));

        Assert.Contains("No calendars are selected", tab.Find("[data-state=calendars-unselected]").TextContent);
        Assert.DoesNotContain("Work event", tab.Markup);
        Assert.Equal("Work", tab.Find(".drawer h4").TextContent);
        Assert.Empty(tab.FindAll("[data-state=calendars-unselected] button"));
        Assert.Null(selected);
    }

    [Fact]
    public async Task NarrowDefaultsToDayAndNavigatesBetweenDayWeekAndToday()
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary", Event("Today event", 0, 1))
        });
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);
        Assert.Single(tab.FindAll("[data-view=day] .calendar-day"));
        tab.Find("[aria-label='Next day']").Click();
        Assert.DoesNotContain("Today event", tab.Markup);
        tab.Find("[aria-label='Previous day']").Click();
        Assert.Contains("Today event", tab.Markup);
        tab.Find("[aria-label='Next day']").Click();
        tab.FindAll("[aria-label='Navigate calendar'] button").Single(e => e.TextContent == "Today").Click();
        Assert.Contains("Today event", tab.Markup);
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Week").Click();
        Assert.Equal(7, tab.FindAll("[data-view=week] .calendar-day").Count);
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Agenda").Click();
        Assert.Equal(["Mon, Mar 9 – Tue, Mar 10 · No events", "Thu, Mar 12 – Sun, Mar 15 · No events"],
            tab.FindAll(".agenda-gap").Select(e => e.TextContent.Trim()));
        Assert.Equal("Wednesday, March 11, 2026", tab.Find(".agenda-day").GetAttribute("aria-label"));
        Assert.Single(_module!.Invocations["revealToday"]);
        Assert.NotEmpty(_module!.Invocations["release"]);
        Assert.Contains("Today event", tab.Find(".calendar-agenda").TextContent);
        await tab.Find(".agenda-day button[aria-label^='Open']").ClickAsync(new());
        Assert.Single(tab.FindAll("[data-view=day] .calendar-day"));
    }

    [Fact]
    public async Task LoadingTransitionsToEmptyAndLinksToCalendarSetup()
    {
        var pending = new TaskCompletionSource<CalendarAccount[]>();
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(pending.Task);
        await using var ui = CreateContext();
        var tab = ui.Render<CalendarTab>(p => p.Add(c => c.Context, View()));
        Assert.Contains("Loading saved calendars", tab.Find("[role=status]").TextContent);

        pending.SetResult([]);
        tab.WaitForAssertion(() => Assert.Equal("./connections/accounts/add?intent=calendar&returnTo=calendar",
            tab.Find("[data-state=calendar-empty] a").GetAttribute("href")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectsMissingCalendarAccessFromTheDrawer(bool hasReadableCalendar)
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(hasReadableCalendar ? [Account("readable", "Readable", "work")] : []);
        IReadOnlyList<PaneAccessGap> gaps = [new("outlook", "Work Outlook", CalendarAccountAccess.Read, "Read calendar")];
        _source.ReadMissingReadAccessAsync(Arg.Any<CancellationToken>()).Returns(gaps);
        await using var ui = CreateContext();
        var tab = Render(ui);

        var links = tab.FindAll(".drawer a");
        Assert.NotEmpty(links);
        Assert.All(links, link =>
        {
            Assert.Equal("Add read calendar access", link.TextContent);
            Assert.Equal("./connections/accounts/outlook?accounts=change&account=outlook&addAccess=calendar.read", link.GetAttribute("href"));
        });
        Assert.Contains("can't read calendars for Work Outlook", tab.Markup);
        Assert.Equal(hasReadableCalendar, tab.FindAll(".drawer .pane-refresh").Count > 0);
    }

    [Fact]
    public async Task TemporaryLoadFailureCanBeRetried()
    {
        var failure = new InvalidOperationException();
        _failures.IsTransient(failure).Returns(true);
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<CalendarAccount[]>(failure), Task.FromResult<CalendarAccount[]>([]));
        await using var ui = CreateContext();
        var tab = Render(ui);
        var alert = tab.Find("[role=alert]");
        Assert.Contains("temporarily unavailable", alert.TextContent);
        alert.QuerySelector("button")!.Click();
        Assert.Empty(tab.FindAll("[role=alert]"));
        Assert.Single(tab.FindAll("[data-state=calendar-empty]"));
    }

    [Fact]
    public async Task RefreshQueuesConnectedAccountsAndIsDisabledWhileRunning()
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary") with { SyncedAt = Now.AddHours(-2) },
            Account("other", "Personal", "primary")
        });
        await using var ui = CreateContext();
        var tab = Render(ui);
        Assert.Contains("Last synced 2 h ago.", tab.Find(".desktop-drawer").TextContent);
        await tab.Find(".desktop-drawer .pane-refresh").ClickAsync(new());
        var queued = _orchestrator.ReceivedCalls().Select(call => (TabWorkRequest)call.GetArguments()[0]!);
        Assert.Equal([(CalendarJobKinds.SyncCalendar, "outlook"), (CalendarJobKinds.SyncCalendar, "other")],
            queued.Select(request => (request.Kind, request.ConnectionAlias)));

        tab.Render(parameters => parameters.Add(c => c.Context, View([
            new("sync", "Today", "Refresh calendars: Work", WorkItemStatus.Running, 0, "Running", Now, [], [],
                CalendarJobKinds.SyncCalendar, "outlook")
        ])));
        Assert.True(tab.Find(".desktop-drawer .pane-refresh").HasAttribute("disabled"));
        Assert.Contains("Refreshing 1 calendar account", tab.Find(".desktop-drawer [role=status]").TextContent);
    }

    [Fact]
    public async Task RefreshQueuesOnlyConnectionsWithAnAvailableCalendarReader()
    {
        // Arrange
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns([
            Account("ready", "Work", "primary"),
            new CalendarAccount("grant-only", "Personal", null, [], null) { CanRefresh = false }
        ]);
        await using var ui = CreateContext();
        var tab = Render(ui);

        // Act
        await tab.Find(".desktop-drawer .pane-refresh").ClickAsync(new());

        // Assert
        var request = Assert.IsType<TabWorkRequest>(Assert.Single(_orchestrator.ReceivedCalls()).GetArguments()[0]);
        Assert.Equal("ready", request.ConnectionAlias);
    }

    [Fact]
    public async Task UnsyncedAccountsCanRefreshAndAFailedAccountDoesNotBlockTheRest()
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            new CalendarAccount("outlook", "Work", null, [], null),
            new CalendarAccount("other", "Personal", null, [], null)
        });
        _orchestrator.QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "outlook"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException("Disconnected.")));
        await using var ui = CreateContext();
        var refreshes = 0;
        var tab = ui.Render<CalendarTab>(p => p.Add(c => c.Context, View() with
        {
            JobsChanged = EventCallback.Factory.Create(this, () => refreshes++)
        }));
        Assert.Contains("Calendars aren't synced yet.", tab.Markup);
        await tab.FindAll("button").Single(e => e.GetAttribute("aria-label") == "Refresh calendars").ClickAsync(new());
        Assert.Equal(1, refreshes);
        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "other"), Arg.Any<CancellationToken>());
        Assert.Contains("Work couldn't be refreshed", tab.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task OlderReadDoesNotReplaceCalendarsReloadedAfterAnAccountChange()
    {
        var pending = new TaskCompletionSource<CalendarAccount[]>();
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(pending.Task,
            Task.FromResult<CalendarAccount[]>([Account("outlook", "Work", "Reconnected")]));
        await using var ui = CreateContext();
        var tab = Render(ui);
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();
        await tab.InvokeAsync(() => changes.Publish(_owner, ChangeTopic.Account("outlook")));
        await tab.InvokeAsync(() => pending.SetResult([Account("outlook", "Work", "Removed")]));
        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Reconnected", tab.Markup);
            Assert.DoesNotContain("Removed", tab.Markup);
        });
    }

    private IRenderedComponent<CalendarTab> Render(BunitContext ui, IReadOnlyList<WorkItemProgress>? jobs = null) =>
        ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context, View(jobs)));

    private PaneViewContext View(IReadOnlyList<WorkItemProgress>? jobs = null) =>
        new(jobs ?? [], null, default, default, OwnerId: _owner);

    private BunitContext CreateContext(bool narrow = false)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(_failures);
        ui.Services.AddSingleton(_source);
        ui.Services.AddSingleton(_orchestrator);
        ui.Services.AddSingleton<IOwnerChanges>(new FakeOwnerChanges(_owner));
        ui.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.Services.AddSingleton<ILogger<CalendarTab>>(NullLogger<CalendarTab>.Instance);
        ui.AddCurrentUser(_owner);
        var module = ui.JSInterop.SetupModule("./_content/TayOs.Panes/calendar.js");
        module.Setup<CalendarDevice>("getDevice").SetResult(new("UTC", narrow));
        module.SetupVoid("watchDetails", _ => true).SetVoidResult();
        module.SetupVoid("layout", _ => true).SetVoidResult();
        module.SetupVoid("release", _ => true).SetVoidResult();
        module.SetupVoid("revealToday", _ => true).SetVoidResult();
        module.SetupVoid("releaseDetails", _ => true).SetVoidResult();
        _module = module;
        return ui;
    }

    private static CalendarAccount Account(string alias, string name, string id, params CalendarEvent[] events) =>
        new(alias, name, new(Now.AddDays(-10), Now.AddDays(10), [new(id, id, events)]), [], Now);

    private static CalendarEvent Event(string title, double start, double end) =>
        new(title, null, title, Now.AddHours(start), Now.AddHours(end), null, null, "busy", "accepted", false);
}
