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
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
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
        ui.AddCurrentUser(owner);

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Title, "Calendar")
            .Add(c => c.Context, new PaneViewContext([], null, default, default)));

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
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new("outlook", "Work", null, [], clock.GetUtcNow().AddMinutes(-10)) { SupportsChanges = true },
            new("gmail", "Personal", null, [], clock.GetUtcNow().AddHours(-2)),
        ]);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var jobsChanged = 0;
        await using var ui = CreateContext(owner, source, orchestrator, clock);

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++))));

        tab.WaitForAssertion(() => Assert.Contains("Calendars last synced 2 h ago.", tab.Find(".pane-command-bar__filters").TextContent));
        Assert.DoesNotContain("in Today", tab.Markup);
        await tab.InvokeAsync(() => RefreshButton(tab).Click());

        Assert.Equal(1, jobsChanged);
        var queued = orchestrator.ReceivedCalls().Select(call => (TabWorkRequest)call.GetArguments()[0]!);
        Assert.Equal([("Calendar", CalendarJobKinds.SyncCalendar, "outlook"), ("Calendar", CalendarJobKinds.SyncCalendar, "gmail")],
            queued.Select(q => (q.Source, q.Kind, q.ConnectionAlias!)));

        tab.Render(parameters => parameters.Add(c => c.Context, new PaneViewContext(
            [new("sync", "Today", "Refresh calendars: Work", WorkItemStatus.Running, 0, "Running", clock.GetUtcNow(), [], [],
                CalendarJobKinds.SyncCalendar, "outlook")], null, default, default)));

        var refresh = RefreshButton(tab);
        Assert.True(refresh.HasAttribute("disabled"));
        Assert.Equal("Refreshing calendars", refresh.GetAttribute("aria-label"));
        Assert.Contains("Refreshing 1 calendar account…", tab.Find(".pane-command-bar [role=status]").TextContent);
    }

    [Fact]
    public async Task RefreshCalendarsQueuesTheRemainingAccountsAndReportsOnesThatCannotBeQueued()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null), new CalendarAccount("gmail", "Personal", null, [], null)]);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.QueueAsync(Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "outlook"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException("Disconnected.")));
        var jobsChanged = 0;
        await using var ui = CreateContext(owner, source, orchestrator, TimeProvider.System);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++))));
        tab.WaitForAssertion(() => Assert.False(RefreshButton(tab).HasAttribute("disabled")));

        await tab.InvokeAsync(() => RefreshButton(tab).Click());

        Assert.Equal(1, jobsChanged);
        await orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "gmail"), Arg.Any<CancellationToken>());
        Assert.Equal("Work couldn't be refreshed. Check Accounts, then try again.", tab.Find("[role=alert]").TextContent.Trim());
    }

    [Fact]
    public async Task EmptyStateOffersRefreshHereWhenNoCalendarsAreSaved()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null) { SupportsChanges = true }]);
        await using var ui = CreateContext(owner, source, Substitute.For<IAgentOrchestratorService>(), TimeProvider.System);

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() => Assert.Contains("then use Refresh calendars", tab.Markup));
        Assert.DoesNotContain("in Today", tab.Markup);
        Assert.Contains("Calendars aren't synced yet.", tab.Find(".pane-command-bar__filters").TextContent);
        Assert.False(RefreshButton(tab).HasAttribute("disabled"));
    }

    [Fact]
    public async Task ReloadsSavedCalendarsWhenTheOwnersCalendarsOrAccountsChange()
    {
        var owner = Guid.NewGuid();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", null, [], null) { SupportsChanges = true }]);
        var changes = new FakeOwnerChanges(owner);
        await using var ui = CreateContext(owner, source, Substitute.For<IAgentOrchestratorService>(), TimeProvider.System);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context,
            new PaneViewContext([], null, default, default, OwnerId: owner)));

        // Job progress, other topics and other owners don't re-read the calendars.
        tab.Render(parameters => parameters.Add(c => c.Context, new PaneViewContext(
            [new("sync", "Calendar", "Refresh", WorkItemStatus.Running, 0, "Running", DateTimeOffset.UnixEpoch, [], [])],
            null, default, default, OwnerId: owner)));
        await tab.InvokeAsync(() => changes.Publish(owner, MailChangeTopics.Inbox("outlook")));
        await tab.InvokeAsync(() => changes.Publish(Guid.NewGuid(), CalendarChangeTopics.Calendar("outlook")));
        await source.Received(1).ReadAsync(Arg.Any<CancellationToken>());

        await tab.InvokeAsync(() => changes.Publish(owner, CalendarChangeTopics.Calendar("outlook")));
        await tab.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Account("outlook")));
        await source.Received(3).ReadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnOlderReadFinishingLastDoesNotReplaceANewerOne()
    {
        var owner = Guid.NewGuid();
        var snapshot = new CalendarSnapshot(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), []);
        var initial = new TaskCompletionSource<CalendarAccount[]>();
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(initial.Task, Task.FromResult<CalendarAccount[]>(
            [new("outlook", "Work", snapshot with { Calendars = [new("new", "Reconnected", [])] }, [], null) { SupportsChanges = true }]));
        var changes = new FakeOwnerChanges(owner);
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

    [Fact]
    public async Task DraftSurvivesReloadAndApplyRequiresAnExplicitUnexpiredReview()
    {
        var owner = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var calendars = new CalendarSnapshot(now, now.AddDays(7), [])
        {
            Calendars = [new("origin", "Origin", []), new("target", "Target", [])],
        };
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            [new CalendarAccount("outlook", "Work", calendars, [], now) { SupportsChanges = true }]);
        var changes = new FakeOwnerChanges(owner);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        await using var ui = CreateContext(owner, source, orchestrator, clock);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        var view = new PaneViewContext([], null, default, default, OwnerId: owner);
        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Title, "Calendar").Add(c => c.Context, view));

        var form = "[aria-label='Primary actions'] fieldset";
        Assert.Equal("Calendar", tab.Find("[role=toolbar] h2").TextContent);
        tab.FindAll($"{form} select")[1].Change("outlook:origin");
        tab.FindAll($"{form} select")[2].Change("outlook:target");
        tab.Find($"{form} input[type=checkbox]").Change(true);
        await tab.InvokeAsync(() => changes.Publish(owner, CalendarChangeTopics.Calendar("outlook")));
        await tab.Find($"{form} button").ClickAsync(new());

        var queued = orchestrator.ReceivedCalls().Select(call => (TabWorkRequest)call.GetArguments()[0]!).ToArray();
        var previewRequest = Assert.Single(queued);
        Assert.Equal(CalendarJobKinds.PreviewCalendarChanges, previewRequest.Kind);
        Assert.Equal(new CalendarChangeRequest(new("outlook", "target"), new DateOnly(2026, 3, 9), null,
            new("outlook", "origin"), true), previewRequest.CalendarChange);

        var previewId = Guid.NewGuid();
        var preview = new WorkItemProgress(previewId.ToString(), "Calendar", "Review Outlook calendar import",
            WorkItemStatus.Completed, 100, "Ready", now, [], [], CalendarJobKinds.PreviewCalendarChanges)
        {
            CalendarPreviewExpires = now.AddMinutes(1),
        };
        tab.Render(parameters => parameters.Add(c => c.Context, view with { WorkItems = [preview] }));
        Assert.Single(orchestrator.ReceivedCalls());
        await tab.Find("[aria-label='Main content'] article button").ClickAsync(new());
        var apply = (TabWorkRequest)orchestrator.ReceivedCalls().Last().GetArguments()[0]!;
        Assert.Equal(CalendarJobKinds.ApplyCalendarChanges, apply.Kind);
        Assert.Equal(previewId, apply.PreviewJobId);

        var used = preview with { Id = "apply", Kind = CalendarJobKinds.ApplyCalendarChanges, ConfirmedCalendarPreviewId = previewId };
        tab.Render(parameters => parameters.Add(c => c.Context, view with { WorkItems = [used, preview] }));
        Assert.Contains("This review has been used.", tab.Markup);
        Assert.Empty(tab.FindAll("[aria-label='Main content'] article button"));

        clock.Advance(TimeSpan.FromMinutes(1));
        tab.Render(parameters => parameters.Add(c => c.Context, view with { WorkItems = [preview] }));
        Assert.Contains("This review expired.", tab.Markup);
        Assert.Empty(tab.FindAll("[aria-label='Main content'] article button"));
    }

    private static BunitContext CreateContext(Guid owner, ICalendarPaneSource source, IAgentOrchestratorService orchestrator, TimeProvider clock)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton(source);
        ui.Services.AddSingleton(orchestrator);
        ui.Services.AddSingleton(clock);
        ui.Services.AddSingleton<ILogger<CalendarTab>>(NullLogger<CalendarTab>.Instance);
        ui.AddCurrentUser(owner);
        return ui;
    }

    private static AngleSharp.Dom.IElement RefreshButton(IRenderedComponent<CalendarTab> tab) => tab.Find(".pane-command-bar__actions button");
}
