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
        await using var ui = CreateContext(narrow: true);
        var (preferences, localTime) = ArrangeDisplayZone(ui, review);
        var tab = Render(ui);
        tab.WaitForState(() => tab.Find(".timed .slot button").GetAttribute("aria-label")!.Contains(localTime));
        await tab.Find(".timed .slot button").ClickAsync(new());
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(new DisplayPreferences("sage", null));

        // Act
        changes.Publish(_owner, IUserDisplayPreferences.Changed);

        // Assert
        tab.WaitForAssertion(() => Assert.Contains($"{review.Start:t}", tab.Find(".timed .slot button").GetAttribute("aria-label")));
        Assert.Equal($"{review.Start:t} – {review.End:t} (UTC)", tab.Find("#calendar-event-detail dd").TextContent);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningAnEventShowsItsTimeInTheDisplayTimeZone(bool floating)
    {
        // Arrange
        var review = Event("Review", 0, 1) with { IsFloating = floating };
        await using var ui = CreateContext(narrow: true);
        var (_, localTime) = ArrangeDisplayZone(ui, review);
        var tab = Render(ui);
        tab.WaitForState(() => tab.Find(".timed .slot button").GetAttribute("aria-label")!.Contains(localTime));

        // Act
        await tab.Find(".timed .slot button").ClickAsync(new());

        // Assert
        Assert.Contains(localTime, tab.Find(".timed .slot button").GetAttribute("aria-label"));
        Assert.Contains(localTime, tab.Find("#calendar-event-detail").TextContent);
    }

    [Fact]
    public async Task ShowsAllDayAndMultiDayEntriesInEachDayAndKeepsOverlapsReadable()
    {
        // Arrange
        var overnight = ArrangeWeekWithAllDayAndOvernightEntries();
        var preview = new WorkItemProgress("preview", "Calendar", "Review Outlook calendar import",
            WorkItemStatus.Completed, 100, "Ready", Now, [], [], CalendarJobKinds.PreviewCalendarChanges);
        await using var ui = CreateContext();

        // Act
        var tab = Render(ui, [preview]);

        // Assert
        Assert.Equal(7, tab.FindAll(".calendar-day").Count);
        Assert.Equal(3, tab.FindAll(".all-day button").Count(e => e.TextContent.Contains("Conference")));
        Assert.Equal(2, tab.FindAll(".all-day button").Count(e => e.TextContent.Contains("On call")));
        var today = tab.Find("[data-today=true]");
        var overnightTime = $"{overnight.Start:MMM d}, {overnight.Start:t} – {overnight.End:MMM d}, {overnight.End:t}";
        var onCall = today.QuerySelectorAll(".all-day button").Single(e => e.TextContent.Contains("On call"));
        Assert.Contains(overnightTime, onCall.TextContent);
        Assert.Contains(overnightTime, onCall.GetAttribute("aria-label"));
        Assert.Equal(["Planning", "Pairing"], today.QuerySelectorAll(".timed button strong").Select(e => e.TextContent));
        Assert.Contains("Now", today.QuerySelector(".calendar-now")!.TextContent);
        Assert.DoesNotContain("Cancelled", tab.Markup);
        Assert.DoesNotContain("Preview changes", tab.Markup);
        Assert.DoesNotContain("Review Outlook calendar import", tab.Markup);
        Assert.DoesNotContain("Cancel operation", tab.Markup);
        Assert.Matches("Planning, .+ – .+, primary, Work", today.QuerySelector(".timed button")!.GetAttribute("aria-label")!);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Fact]
    public async Task OpeningAnOvernightEntryShowsItsSpanWithoutALocation()
    {
        // Arrange
        var overnight = ArrangeWeekWithAllDayAndOvernightEntries();
        await using var ui = CreateContext();
        var tab = Render(ui);
        var overnightTime = $"{overnight.Start:MMM d}, {overnight.Start:t} – {overnight.End:MMM d}, {overnight.End:t}";
        var onCall = tab.Find("[data-today=true]").QuerySelectorAll(".all-day button").Single(e => e.TextContent.Contains("On call"));

        // Act
        await onCall.ClickAsync(new());

        // Assert
        Assert.Contains(overnightTime, tab.Find("#calendar-event-detail").TextContent);
        Assert.DoesNotContain("Location", tab.Find("#calendar-event-detail").TextContent);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Fact]
    public async Task OpeningATimedEventShowsItsAvailabilityLocationAndCalendar()
    {
        // Arrange
        ArrangeWeekWithAllDayAndOvernightEntries();
        await using var ui = CreateContext();
        var tab = Render(ui);
        var planning = tab.Find("[data-today=true]").QuerySelector(".timed button")!;

        // Act
        await planning.ClickAsync(new());

        // Assert
        Assert.Contains("Busy", tab.Find("#calendar-event-detail").TextContent);
        Assert.Contains("LocationRoom 4", tab.Find("#calendar-event-detail").TextContent);
        Assert.Contains("primary · Work", tab.Find("#calendar-event-detail").TextContent);
        Assert.Empty(_orchestrator.ReceivedCalls());
    }

    [Fact]
    public async Task PlacesTimedEventsOnAnHourGridWithOverlapsSideBySide()
    {
        // Arrange
        ArrangeTimedEvents();
        await using var ui = CreateContext(narrow: true);

        // Act
        var tab = Render(ui);

        // Assert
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
    }

    [Fact]
    public async Task OpeningAGridEventShowsAClosableDetailHeader()
    {
        // Arrange
        ArrangeTimedEvents();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);
        var review = tab.FindAll(".slot button").Single(e => e.TextContent.Contains("Review"));

        // Act
        await review.ClickAsync(new());

        // Assert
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
        // Arrange
        await using var ui = CreateContext(narrow: true);
        ArrangeLateEventTheDayAfterTomorrow(ui, hour);

        // Act
        Render(ui);

        // Assert
        Assert.Equal(minutes, _module!.Invocations["layout"][^1].Arguments[2]);
    }

    [Theory]
    [InlineData(1, 14 * 60)]
    [InlineData(2, 480)]
    public async Task NavigatingToAnotherDayOpensAtTheFirstEventOrTheWorkingDay(int days, int minutes)
    {
        // Arrange
        await using var ui = CreateContext(narrow: true);
        ArrangeLateEventTheDayAfterTomorrow(ui, 10.5);
        var tab = Render(ui);
        for (var day = 1; day < days; day++)
        {
            tab.Find("[aria-label='Next day']").Click();
        }

        // Act
        tab.Find("[aria-label='Next day']").Click();

        // Assert
        Assert.Equal(minutes, _module!.Invocations["layout"][^1].Arguments[2]);
    }

    [Fact]
    public async Task RerenderingTheSameDayDoesNotMoveTheScrollPosition()
    {
        // Arrange
        await using var ui = CreateContext(narrow: true);
        ArrangeLateEventTheDayAfterTomorrow(ui, 10.5);
        var tab = Render(ui);
        tab.Find("[aria-label='Next day']").Click();
        tab.Find("[aria-label='Next day']").Click();

        // Act
        tab.Render(parameters => parameters.Add(c => c.Context, View()));

        // Assert
        Assert.Null(_module!.Invocations["layout"][^1].Arguments[2]);
    }

    [Fact]
    public async Task CalendarDrawerLetsReadersSelectCalendarsWithoutLeavingDateNavigation()
    {
        // Arrange
        ArrangeExcludedWorkAndIncludedPersonalCalendars();
        await using var ui = CreateContext();
        PaneDestination? selected = null;
        var navigation = new PaneNavigation(new("calendar"),
            EventCallback.Factory.Create<PaneDestination>(this, destination => selected = destination));

        // Act
        var tab = ui.Render<CalendarTab>(p => p.AddCascadingValue(navigation).Add(c => c.Context, View()));

        // Assert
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
    }

    [Fact]
    public async Task SelectingACalendarSavesTheChoiceAndShowsItsEvents()
    {
        // Arrange
        var work = ArrangeExcludedWorkAndIncludedPersonalCalendars();
        await using var ui = CreateContext();
        var tab = Render(ui);
        _source.SetIncludedAsync("outlook", "primary", true, Arg.Any<CancellationToken>())
            .Returns(_ => { work.Excluded.Remove("primary"); return Task.FromResult(true); });

        // Act
        await tab.Find("section[aria-label='Work'] input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });

        // Assert
        await _source.Received(1).SetIncludedAsync("outlook", "primary", true, Arg.Any<CancellationToken>());
        Assert.Contains("Work event", tab.Markup);
    }

    [Fact]
    public async Task FailedCalendarSelectionRestoresTheSavedChoiceAndExplainsTheFailure()
    {
        // Arrange
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { work });
        _source.SetIncludedAsync("outlook", "primary", false, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        await using var ui = CreateContext();
        var tab = Render(ui);
        var checkbox = tab.Find("section[aria-label='Work'] input[type=checkbox]");

        // Act
        await checkbox.ChangeAsync(new ChangeEventArgs { Value = false });

        // Assert
        Assert.True(tab.Find("section[aria-label='Work'] input[type=checkbox]").HasAttribute("checked"));
        Assert.Contains("couldn't be changed", tab.Find(".desktop-drawer [role=alert]").TextContent);
        Assert.Contains("Work event", tab.Markup);
    }

    [Fact]
    public async Task DeselectingACalendarClosesItsOpenEventDetails()
    {
        // Arrange
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            work, Account("other", "Personal", "primary", Event("Personal event", 0, 1))
        });
        await using var ui = CreateContext();
        var tab = Render(ui);
        await tab.InvokeAsync(() => tab.FindAll(".event-card").Single(e => e.TextContent.Contains("Work event")).Click());
        work.Excluded.Add("primary");
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();

        // Act
        var detailBeforeDeselecting = tab.Find("#calendar-event-detail").TextContent;
        await tab.InvokeAsync(() => changes.Publish(_owner, CalendarChangeTopics.Calendar("outlook")));

        // Assert
        Assert.Contains("Work event", detailBeforeDeselecting);
        tab.WaitForAssertion(() => Assert.DoesNotContain("Work event", tab.Markup));
        Assert.Contains("Personal event", tab.Markup);
    }

    [Fact]
    public async Task NoSelectedCalendarsShowsAnEmptyStateWithoutAShortcut()
    {
        // Arrange
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        work.Excluded.Add("primary");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { work });
        await using var ui = CreateContext();
        PaneDestination? selected = null;
        var navigation = new PaneNavigation(new("calendar"),
            EventCallback.Factory.Create<PaneDestination>(this, destination => selected = destination));

        // Act
        var tab = ui.Render<CalendarTab>(p => p.AddCascadingValue(navigation).Add(c => c.Context, View()));

        // Assert
        Assert.Contains("No calendars are selected", tab.Find("[data-state=calendars-unselected]").TextContent);
        Assert.DoesNotContain("Work event", tab.Markup);
        Assert.Equal("Work", tab.Find(".drawer h4").TextContent);
        Assert.Empty(tab.FindAll("[data-state=calendars-unselected] button"));
        Assert.Null(selected);
    }

    [Fact]
    public async Task NarrowDefaultsToDayView()
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Single(tab.FindAll("[data-view=day] .calendar-day"));
        Assert.Contains("Today event", tab.Markup);
    }

    [Fact]
    public async Task NextDayLeavesTodaysEvents()
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);

        // Act
        tab.Find("[aria-label='Next day']").Click();

        // Assert
        Assert.DoesNotContain("Today event", tab.Markup);
    }

    [Theory]
    [InlineData("Previous day")]
    [InlineData("Today")]
    public async Task NavigatingBackFromTheNextDayShowsTodaysEvents(string button)
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);
        tab.Find("[aria-label='Next day']").Click();
        var back = button == "Today"
            ? tab.FindAll("[aria-label='Navigate calendar'] button").Single(e => e.TextContent == "Today")
            : tab.Find($"[aria-label='{button}']");

        // Act
        back.Click();

        // Assert
        Assert.Contains("Today event", tab.Markup);
    }

    [Fact]
    public async Task WeekViewShowsSevenDays()
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);

        // Act
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Week").Click();

        // Assert
        Assert.Equal(7, tab.FindAll("[data-view=week] .calendar-day").Count);
    }

    [Fact]
    public async Task AgendaViewSummarizesEmptyDaysAndRevealsToday()
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Week").Click();

        // Act
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Agenda").Click();

        // Assert
        Assert.Equal(["Mon, Mar 9 – Tue, Mar 10 · No events", "Thu, Mar 12 – Sun, Mar 15 · No events"],
            tab.FindAll(".agenda-gap").Select(e => e.TextContent.Trim()));
        Assert.Equal("Wednesday, March 11, 2026", tab.Find(".agenda-day").GetAttribute("aria-label"));
        Assert.Single(_module!.Invocations["revealToday"]);
        Assert.NotEmpty(_module!.Invocations["release"]);
        Assert.Contains("Today event", tab.Find(".calendar-agenda").TextContent);
    }

    [Fact]
    public async Task OpeningAnAgendaDayShowsItsDayView()
    {
        // Arrange
        ArrangeTodayEvent();
        await using var ui = CreateContext(narrow: true);
        var tab = Render(ui);
        tab.FindAll("[aria-label='Calendar view'] button").Single(e => e.TextContent == "Agenda").Click();

        // Act
        await tab.Find(".agenda-day button[aria-label^='Open']").ClickAsync(new());

        // Assert
        Assert.Single(tab.FindAll("[data-view=day] .calendar-day"));
    }

    [Fact]
    public async Task LoadingShowsAStatusUntilCalendarsArrive()
    {
        // Arrange
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource<CalendarAccount[]>().Task);
        await using var ui = CreateContext();

        // Act
        var tab = ui.Render<CalendarTab>(p => p.Add(c => c.Context, View()));

        // Assert
        Assert.Contains("Loading saved calendars", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task LoadingTransitionsToEmptyAndLinksToCalendarSetup()
    {
        // Arrange
        var pending = new TaskCompletionSource<CalendarAccount[]>();
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(pending.Task);
        await using var ui = CreateContext();
        var tab = ui.Render<CalendarTab>(p => p.Add(c => c.Context, View()));

        // Act
        pending.SetResult([]);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("./connections/accounts/add?intent=calendar&returnTo=calendar",
            tab.Find("[data-state=calendar-empty] a").GetAttribute("href")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectsMissingCalendarAccessFromTheDrawer(bool hasReadableCalendar)
    {
        // Arrange
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(hasReadableCalendar ? [Account("readable", "Readable", "work")] : []);
        IReadOnlyList<PaneAccessGap> gaps = [new("outlook", "Work Outlook", CalendarAccountAccess.Read, "Read calendar")];
        _source.ReadMissingReadAccessAsync(Arg.Any<CancellationToken>()).Returns(gaps);
        await using var ui = CreateContext();

        // Act
        var tab = Render(ui);

        // Assert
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
    public async Task TemporaryLoadFailureShowsAnAlert()
    {
        // Arrange
        ArrangeTemporaryLoadFailure();
        await using var ui = CreateContext();

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Contains("temporarily unavailable", tab.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task TemporaryLoadFailureCanBeRetried()
    {
        // Arrange
        ArrangeTemporaryLoadFailure();
        await using var ui = CreateContext();
        var tab = Render(ui);

        // Act
        tab.Find("[role=alert]").QuerySelector("button")!.Click();

        // Assert
        Assert.Empty(tab.FindAll("[role=alert]"));
        Assert.Single(tab.FindAll("[data-state=calendar-empty]"));
    }

    [Fact]
    public async Task DrawerShowsWhenCalendarsWereLastSynced()
    {
        // Arrange
        ArrangeSyncedAndUnsyncedAccounts();
        await using var ui = CreateContext();

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Contains("Last synced 2 h ago.", tab.Find(".desktop-drawer").TextContent);
    }

    [Fact]
    public async Task RefreshQueuesConnectedAccounts()
    {
        // Arrange
        ArrangeSyncedAndUnsyncedAccounts();
        await using var ui = CreateContext();
        var tab = Render(ui);

        // Act
        await tab.Find(".desktop-drawer .pane-refresh").ClickAsync(new());

        // Assert
        var queued = _orchestrator.ReceivedCalls().Select(call => (TabWorkRequest)call.GetArguments()[0]!);
        Assert.Equal([(CalendarJobKinds.SyncCalendar, "outlook"), (CalendarJobKinds.SyncCalendar, "other")],
            queued.Select(request => (request.Kind, request.ConnectionAlias)));
    }

    [Fact]
    public async Task RefreshIsDisabledWhileASyncIsRunning()
    {
        // Arrange
        ArrangeSyncedAndUnsyncedAccounts();
        await using var ui = CreateContext();
        var tab = Render(ui);

        // Act
        tab.Render(parameters => parameters.Add(c => c.Context, View([
            new("sync", "Today", "Refresh calendars: Work", WorkItemStatus.Running, 0, "Running", Now, [], [],
                CalendarJobKinds.SyncCalendar, "outlook")
        ])));

        // Assert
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
    public async Task UnsyncedAccountsSayTheyAreNotSyncedYet()
    {
        // Arrange
        ArrangeUnsyncedAccounts();
        await using var ui = CreateContext();

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Contains("Calendars aren't synced yet.", tab.Markup);
    }

    [Fact]
    public async Task UnsyncedAccountsCanRefreshAndAFailedAccountDoesNotBlockTheRest()
    {
        // Arrange
        ArrangeUnsyncedAccounts();
        _orchestrator.QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "outlook"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException("Disconnected.")));
        await using var ui = CreateContext();
        var refreshes = 0;
        var tab = ui.Render<CalendarTab>(p => p.Add(c => c.Context, View() with
        {
            JobsChanged = EventCallback.Factory.Create(this, () => refreshes++)
        }));

        // Act
        await tab.FindAll("button").Single(e => e.GetAttribute("aria-label") == "Refresh calendars").ClickAsync(new());

        // Assert
        Assert.Equal(1, refreshes);
        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "other"), Arg.Any<CancellationToken>());
        Assert.Contains("Work couldn't be refreshed", tab.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task OlderReadDoesNotReplaceCalendarsReloadedAfterAnAccountChange()
    {
        // Arrange
        var pending = new TaskCompletionSource<CalendarAccount[]>();
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(pending.Task,
            Task.FromResult<CalendarAccount[]>([Account("outlook", "Work", "Reconnected")]));
        await using var ui = CreateContext();
        var tab = Render(ui);
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();
        await tab.InvokeAsync(() => changes.Publish(_owner, ChangeTopic.Account("outlook")));

        // Act
        await tab.InvokeAsync(() => pending.SetResult([Account("outlook", "Work", "Removed")]));

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Reconnected", tab.Markup);
            Assert.DoesNotContain("Removed", tab.Markup);
        });
    }

    private (IUserDisplayPreferences Preferences, string LocalTime) ArrangeDisplayZone(BunitContext ui, CalendarEvent review)
    {
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { Account("work", "Work", "primary", review) });
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var preferences = Substitute.For<IUserDisplayPreferences>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(new DisplayPreferences("sage", zone));
        ui.Services.AddSingleton(preferences);
        var localTime = (review.IsFloating ? review.Start : TimeZoneInfo.ConvertTime(review.Start, zone)).ToString("t");
        return (preferences, localTime);
    }

    private CalendarEvent ArrangeWeekWithAllDayAndOvernightEntries()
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
        return overnight;
    }

    private void ArrangeTimedEvents() =>
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary",
                Event("Review", -1.5, 0), Event("Sync", -1, .5), Event("Lunch", .5, 1.5),
                Event("Check-in", 2, 2.1), Event("Call", 2.25, 3), Event("Late", 13, 13.5))
        });

    private void ArrangeLateEventTheDayAfterTomorrow(BunitContext ui, double hour)
    {
        var tomorrow = new DateTimeOffset(Now.Date, TimeSpan.Zero).AddDays(1);
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary", new CalendarEvent("late", null, "Late", tomorrow.AddDays(1).AddHours(14),
                tomorrow.AddDays(1).AddHours(15), null, null, "busy", "accepted", false))
        });
        ((FakeTimeProvider)ui.Services.GetRequiredService<TimeProvider>()).SetUtcNow(tomorrow.AddHours(hour));
    }

    private CalendarAccount ArrangeExcludedWorkAndIncludedPersonalCalendars()
    {
        var work = Account("outlook", "Work", "primary", Event("Work event", 0, 1));
        work.Excluded.Add("primary");
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            work, Account("other", "Personal", "primary", Event("Personal event", 0, 1))
        });
        return work;
    }

    private void ArrangeTodayEvent() =>
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary", Event("Today event", 0, 1))
        });

    private void ArrangeTemporaryLoadFailure()
    {
        var failure = new InvalidOperationException();
        _failures.IsTransient(failure).Returns(true);
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<CalendarAccount[]>(failure), Task.FromResult<CalendarAccount[]>([]));
    }

    private void ArrangeSyncedAndUnsyncedAccounts() =>
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            Account("outlook", "Work", "primary") with { SyncedAt = Now.AddHours(-2) },
            Account("other", "Personal", "primary")
        });

    private void ArrangeUnsyncedAccounts() =>
        _source.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] {
            new CalendarAccount("outlook", "Work", null, [], null),
            new CalendarAccount("other", "Personal", null, [], null)
        });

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
