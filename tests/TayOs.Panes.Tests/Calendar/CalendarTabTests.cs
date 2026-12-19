using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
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
    [Fact]
    public async Task OnlyCalendarsThatSupportChangesAreOffered()
    {
        var owner = Guid.NewGuid();
        var snapshot = new CalendarSnapshot(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), []);
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
        [
            new("outlook", "Work", snapshot with { Calendars = [new("work-calendar", "Calendar", [])] }, [], null) { SupportsChanges = true },
            new("gmail", "Personal", snapshot with { Calendars = [new("primary", "Google calendar", [])] }, [], null)
        ]);
        await using var ui = new BunitContext();
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton(source);
        ui.Services.AddSingleton(Substitute.For<IAgentOrchestratorService>());
        ui.Services.AddSingleton(TimeProvider.System);
        ui.Services.AddSingleton<ILogger<CalendarTab>>(NullLogger<CalendarTab>.Instance);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Work / Calendar", tab.Markup);
            Assert.DoesNotContain("Google calendar", tab.Markup);
        });
    }

    [Fact]
    public async Task RefreshCalendarsQueuesEveryAccountAndIsDisabledWhileRunning()
    {
        var owner = Guid.NewGuid();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 9, 8, 0, 0, TimeSpan.Zero));
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
        [
            new("outlook", "Work", null, [], clock.GetUtcNow().AddMinutes(-10)) { SupportsChanges = true },
            new("gmail", "Personal", null, [], clock.GetUtcNow().AddHours(-2)),
        ]);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var jobsChanged = 0;
        await using var ui = CreateContext(owner, source, orchestrator, clock);

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++))));

        tab.WaitForAssertion(() => Assert.Equal("Calendars last synced 2 h ago.", tab.Find(".calendar-refresh__synced").TextContent));
        Assert.DoesNotContain("in Today", tab.Markup);
        await tab.InvokeAsync(() => RefreshButton(tab).Click());

        Assert.Equal(1, jobsChanged);
        var queued = orchestrator.ReceivedCalls().Select(call => ((Guid)call.GetArguments()[0]!, (TabWorkRequest)call.GetArguments()[1]!)).ToArray();
        Assert.Equal([(owner, "Calendar", JobKind.SyncCalendar, "outlook"), (owner, "Calendar", JobKind.SyncCalendar, "gmail")],
            queued.Select(q => (q.Item1, q.Item2.Source, q.Item2.Kind, q.Item2.ConnectionAlias!)));

        tab.Render(parameters => parameters.Add(c => c.Context, new PaneViewContext(
            [new("sync", "Today", "Refresh calendars: Work", WorkItemStatus.Running, 0, "Running", clock.GetUtcNow(), [], [],
                JobKind.SyncCalendar, "outlook")], null, default, default)));

        var refresh = RefreshButton(tab);
        Assert.True(refresh.HasAttribute("disabled"));
        Assert.Equal("Refreshing calendars", refresh.GetAttribute("aria-label"));
        Assert.Contains("Refreshing 1 calendar account…", tab.Find(".calendar-refresh [role=status]").TextContent);
    }

    [Fact]
    public async Task RefreshCalendarsQueuesTheRemainingAccountsAndReportsOnesThatCannotBeQueued()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null), new CalendarAccount("gmail", "Personal", null, [], null)]);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.QueueAsync(owner, Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "outlook"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException("Disconnected.")));
        var jobsChanged = 0;
        await using var ui = CreateContext(owner, source, orchestrator, TimeProvider.System);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++))));
        tab.WaitForAssertion(() => Assert.False(RefreshButton(tab).HasAttribute("disabled")));

        await tab.InvokeAsync(() => RefreshButton(tab).Click());

        Assert.Equal(1, jobsChanged);
        await orchestrator.Received(1).QueueAsync(owner, Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "gmail"), Arg.Any<CancellationToken>());
        Assert.Equal("Work couldn't be refreshed. Check Accounts, then try again.", tab.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task EmptyStateOffersRefreshHereWhenNoCalendarsAreSaved()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null) { SupportsChanges = true }]);
        await using var ui = CreateContext(owner, source, Substitute.For<IAgentOrchestratorService>(), TimeProvider.System);

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() => Assert.Contains("then use Refresh calendars", tab.Markup));
        Assert.DoesNotContain("in Today", tab.Markup);
        Assert.Equal("Calendars aren't synced yet.", tab.Find(".calendar-refresh__synced").TextContent);
        Assert.False(RefreshButton(tab).HasAttribute("disabled"));
    }

    [Fact]
    public async Task ReloadsSavedCalendarsWhenTheOwnersCalendarsOrAccountsChange()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null) { SupportsChanges = true }]);
        var changes = new FakeOwnerChanges();
        await using var ui = CreateContext(owner, source, Substitute.For<IAgentOrchestratorService>(), TimeProvider.System);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, OwnerId: owner)));

        // Job progress, other topics and other owners don't re-read the calendars.
        tab.Render(parameters => parameters.Add(c => c.Context, new PaneViewContext(
            [new("sync", "Calendar", "Refresh", WorkItemStatus.Running, 0, "Running", DateTimeOffset.UnixEpoch, [], [])],
            null, default, default, OwnerId: owner)));
        await tab.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Inbox("outlook")));
        await tab.InvokeAsync(() => changes.Publish(Guid.NewGuid(), ChangeTopic.Calendar("outlook")));
        await source.Received(1).ReadAsync(owner, Arg.Any<CancellationToken>());

        await tab.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Calendar("outlook")));
        await tab.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Account("outlook")));
        await source.Received(3).ReadAsync(owner, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnOlderReadFinishingLastDoesNotReplaceANewerOne()
    {
        var owner = Guid.NewGuid();
        var snapshot = new CalendarSnapshot(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), []);
        var initial = new TaskCompletionSource<CalendarAccount[]>();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(initial.Task, Task.FromResult<CalendarAccount[]>(
            [new("outlook", "Work", snapshot with { Calendars = [new("new", "Reconnected", [])] }, [], null) { SupportsChanges = true }]));
        var changes = new FakeOwnerChanges();
        await using var ui = CreateContext(owner, source, Substitute.For<IAgentOrchestratorService>(), TimeProvider.System);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, OwnerId: owner)));

        await tab.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Account("outlook")));
        await tab.InvokeAsync(() => initial.SetResult(
            [new("outlook", "Work", snapshot with { Calendars = [new("old", "Removed", [])] }, [], null) { SupportsChanges = true }]));

        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Work / Reconnected", tab.Markup);
            Assert.DoesNotContain("Work / Removed", tab.Markup);
        });
    }

    private static BunitContext CreateContext(Guid owner, ICalendarPaneSource source, IAgentOrchestratorService orchestrator, TimeProvider clock)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton(source);
        ui.Services.AddSingleton(orchestrator);
        ui.Services.AddSingleton(clock);
        ui.Services.AddSingleton<ILogger<CalendarTab>>(NullLogger<CalendarTab>.Instance);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        return ui;
    }

    private static AngleSharp.Dom.IElement RefreshButton(IRenderedComponent<CalendarTab> tab) => tab.Find(".calendar-refresh button");
}
