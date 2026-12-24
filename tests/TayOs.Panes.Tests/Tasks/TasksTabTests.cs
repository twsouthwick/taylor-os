using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Tasks;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tasks;
using Xunit;

namespace TayOs.Panes.Tests.Tasks;

[Trait("Category", "Unit")]
public sealed class TasksTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 1, 0, 0, TimeSpan.Zero);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly IAgentOrchestratorService _jobs = Substitute.For<IAgentOrchestratorService>();

    [Fact]
    public void GroupsListsByAccountAndShowsDueDatesCompletionAndPlainTextNotes()
    {
        var inputs = new Inputs(new([
            Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal",
                ("Finished", new DateDue(new(2026, 12, 1)), true, null),
                ("Due today", new TimedDue(Now), false, null),
                ("Past due", new DateDue(new(2026, 12, 22)), false, "<b>Not markup</b>\nSecond line"))),
            Source("work", "Work", TaskSourceStatus.Fresh, List("work", ("Work task", null, false, null)))
        ], []));
        using var ui = CreateContext(inputs, out _);
        var tab = Render(ui);

        var groups = tab.FindAll(".task-account");
        Assert.Equal(["Personal", "Work"], groups.Select(group => group.GetAttribute("aria-label")));
        Assert.All(groups, group => Assert.Equal("Inbox", group.QuerySelector("li button")!.TextContent));
        Assert.Equal(["Past due", "Due today"], Titles(tab));
        var rows = tab.FindAll(".control-list li");
        Assert.Contains($"Due {new DateOnly(2026, 12, 22):d}", rows[0].TextContent);
        Assert.Contains("Overdue", rows[0].TextContent);
        Assert.Contains($"Due {new DateOnly(2026, 12, 23):d}", rows[1].TextContent);
        Assert.DoesNotContain("Overdue", rows[1].TextContent);

        tab.Find("button[aria-label='View notes for Past due']").Click();
        Assert.Equal("<b>Not markup</b>\nSecond line", tab.Find(".task-notes").TextContent);
        Assert.Empty(tab.FindAll(".task-notes b"));
        Assert.Contains("Personal / Inbox", tab.Find(".task-notes-detail").TextContent);

        Button(tab, "Show completed").Click();
        Assert.Equal(["Past due", "Due today", "Finished"], Titles(tab));
        Assert.Contains("Completed", tab.FindAll(".control-list li")[2].TextContent);
        tab.Find("[aria-label=Work] li button").Click();
        Assert.Equal(["Work task"], Titles(tab));
        Assert.Empty(tab.FindAll(".task-notes"));
    }

    [Fact]
    public void DistinguishesAnEmptyListFromFailedAndReconnectSources()
    {
        var inputs = new Inputs(new([
            Source("empty", "Empty account", TaskSourceStatus.Fresh, List("empty")),
            Source("stale", "Stale account", TaskSourceStatus.Stale, List("stale")),
            Source("failed", "Failed account", TaskSourceStatus.Unavailable),
            Source("reconnect", "Reconnect account", TaskSourceStatus.Reconnect)
        ], [new("missing", "Mail only", ConnectedAccountAccess.TasksRead)]));
        using var ui = CreateContext(inputs, out _);
        var tab = Render(ui);

        Assert.Contains("This list has no tasks.", tab.Find("[data-state=tasks-empty]").TextContent);
        Assert.Contains("Last refreshed just now.", tab.Find("[aria-label='Empty account'] [role=status]").TextContent);
        Assert.Contains("Tasks are unavailable.", tab.Find("[aria-label='Failed account'] [role=status]").TextContent);
        Assert.Contains("Reconnect this account", tab.Find("[aria-label='Reconnect account'] [role=status]").TextContent);
        Assert.Equal("./accounts", tab.Find("[aria-label='Reconnect account'] a").GetAttribute("href"));
        Assert.Equal("./accounts", tab.Find("[data-state=task-access-missing] a").GetAttribute("href"));

        tab.Find("[aria-label='Stale account'] li button").Click();
        Assert.Contains("Refresh failed", tab.Find("[data-state=task-list-status]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=tasks-empty]"));
    }

    [Fact]
    public async Task RefreshQueuesOnlyThatAccountAndOnlyTasksChangesReload()
    {
        var source = Source("work", "Work", TaskSourceStatus.Fresh, List("work"));
        var inputs = new Inputs(new([source], []));
        using var ui = CreateContext(inputs, out var changes);
        var tab = Render(ui);
        await tab.Find("button[aria-label='Refresh tasks for Work']").ClickAsync(new());
        await _jobs.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(request =>
            request.Kind == TaskJobKinds.Refresh && request.ConnectionAlias == "work"), Arg.Any<CancellationToken>());

        tab.Render(parameters => parameters.Add(component => component.Context, View([
            new("refresh", "Tasks", "Refresh tasks", WorkItemStatus.Running, 0, "", Now, [], [], TaskJobKinds.Refresh, "work")
        ])));
        Assert.Contains("Refreshing tasks", tab.Find("[aria-label=Work] [role=status]").TextContent);
        Assert.True(tab.Find("button[aria-label='Refresh tasks for Work']").HasAttribute("disabled"));
        await tab.InvokeAsync(() => changes.Publish(_owner, ChangeTopic.Jobs));
        await tab.InvokeAsync(() => changes.Publish(Guid.NewGuid(), TaskChangeTopics.Sources("work")));
        Assert.Equal(1, inputs.Reads);

        inputs.Data = new([source with { Status = TaskSourceStatus.Reconnect, Lists = [] }], []);
        await tab.InvokeAsync(() => changes.Publish(_owner, TaskChangeTopics.Sources("work")));
        tab.WaitForAssertion(() => Assert.Equal(2, inputs.Reads));
        Assert.Empty(tab.FindAll("[data-state=tasks-empty]"));
    }

    [Fact]
    public void ATodayDestinationSelectsItsListAndTaskOnce()
    {
        var inputs = new Inputs(new([
            Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal", ("Personal task", null, false, null))),
            Source("work", "Work", TaskSourceStatus.Fresh, List("work", ("Send report", null, false, "Quarterly numbers")))
        ], []));
        using var ui = CreateContext(inputs, out _);
        var tab = ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(value => value.Value, new PaneNavigation(new(TasksPaneView.PaneId, "inbox", "work", "Send report"), default))
            .AddChildContent<TasksTab>(child => child.Add(component => component.Context, View())));

        tab.WaitForAssertion(() => Assert.Equal("Quarterly numbers", tab.Find(".task-notes").TextContent));
        Assert.Equal(["Send report"], tab.FindAll(".control-list li strong").Select(element => element.TextContent));

        tab.Find("[aria-label=Personal] li button").Click();
        tab.Render(parameters => parameters.Add(value => value.Value,
                new PaneNavigation(new(TasksPaneView.PaneId, "inbox", "work", "Send report"), default))
            .AddChildContent<TasksTab>(child => child.Add(component => component.Context, View())));
        Assert.Equal(["Personal task"], tab.FindAll(".control-list li strong").Select(element => element.TextContent));
    }

    private BunitContext CreateContext(Inputs inputs, out FakeOwnerChanges changes)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(_owner);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.Services.AddSingleton<ITasksPaneInputs>(inputs);
        ui.Services.AddSingleton(_jobs);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.Services.AddSingleton(new PaneRoutes([new AccountsPaneView()]));
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/tasks.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        return ui;
    }

    private IRenderedComponent<TasksTab> Render(BunitContext ui) =>
        ui.Render<TasksTab>(parameters => parameters.Add(component => component.Context, View()));

    private PaneViewContext View(IReadOnlyList<WorkItemProgress>? jobs = null) =>
        new(jobs ?? [], null, default, default, OwnerId: _owner);

    private TaskSourceSnapshot Source(string alias, string name, TaskSourceStatus status, params TaskListSnapshot[] lists) =>
        new(new(_owner, alias, Guid.NewGuid()), name, false, status,
            status is TaskSourceStatus.Fresh or TaskSourceStatus.Stale ? Now : null, lists);

    private static TaskListSnapshot List(string alias, params (string Title, TaskDue? Due, bool Completed, string? Notes)[] items)
    {
        var key = new TaskListKey(alias, "inbox");
        return new(new(key, "Inbox"), items.Select(item => new TaskItem(new(key, item.Title),
            new(item.Title, item.Notes, item.Due), item.Completed, "v1")).ToArray());
    }

    private static string[] Titles(IRenderedComponent<TasksTab> tab) =>
        tab.FindAll(".control-list li strong").Select(element => element.TextContent).ToArray();

    private static IElement Button(IRenderedComponent<TasksTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class Inputs(TasksPaneData data) : ITasksPaneInputs
    {
        public TasksPaneData Data { get; set; } = data;
        public int Reads { get; private set; }

        public Task<TasksPaneData> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Data);
        }
    }
}
