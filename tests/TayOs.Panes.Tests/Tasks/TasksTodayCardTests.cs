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
public sealed class TasksTodayCardTests
{
    // 17:00 on 23 December in Los Angeles, already 24 December in UTC.
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 1, 0, 0, TimeSpan.Zero);
    private readonly Guid _owner = Guid.NewGuid();
    private const int MaxShown = 8;
    private readonly List<PaneDestination> _navigated = [];

    [Fact]
    public void TodayLabelsOnlyInherentlyReadOnlyTaskSourcesAndKeepsTheMissingReadAccessLink()
    {
        // Arrange
        var inputs = new Inputs(new([
            Source("saved", "Saved", TaskSourceStatus.Stale,
                List("saved", "Inbox", ("Saved task", new DateDue(new(2026, 12, 23)), false)))
                with { IsReadOnlySource = true, CanChangeAccess = false },
            Source("read", "Read grant", TaskSourceStatus.Fresh),
            Source("write", "Write grant", TaskSourceStatus.Fresh) with { HasWriteGrant = true }
        ], [new("missing", "Mail only", TasksAccountAccess.Read)]));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() =>
        {
            var notice = Assert.Single(card.FindAll("[data-state=tasks-today-read-only]"));
            Assert.Equal("Saved: Read-only source", notice.TextContent.Trim());
            Assert.Null(notice.QuerySelector("a"));
            Assert.Contains("Saved: Refresh failed", card.Find("[data-state=tasks-today-stale]").TextContent);
            Assert.Equal(["Saved task"], Titles(card));
            Assert.Equal("./connections/accounts", card.Find("[data-state=tasks-today-no-access] a").GetAttribute("href"));
            Assert.DoesNotContain("Change access", card.Markup);
        });
    }

    [Fact]
    public void ClassifiesDueDatesInTheUsersTimeZoneAndKeepsDateOnlyDatesUnshifted()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        using var ui = CreateContext(DueDateInputs(), clock);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Equal(["Last week", "Late yesterday", "Before midnight", "Due today"], Titles(card)));
        var rows = card.FindAll(".tasks-today__task");
        Assert.Contains("Overdue", rows[0].TextContent);
        Assert.Contains("Overdue", rows[1].TextContent);
        Assert.Equal("Overdue · Dec 22", rows[1].QuerySelector(".tasks-today__meta")!.TextContent.Trim());
        Assert.DoesNotContain("Overdue", rows[2].TextContent);
        Assert.Contains("Due today", rows[3].TextContent);
        Assert.Equal("Personal · Inbox", card.Find(".tasks-today__source").TextContent.Trim());
        Assert.All(rows, row => Assert.DoesNotContain("Personal", row.TextContent));
        Assert.Empty(card.FindAll("[data-state=tasks-today-nothing-due]"));
    }

    [Fact]
    public void LocalMidnightReclassifiesTasksWithoutReadingAgain()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = DueDateInputs();
        using var ui = CreateContext(inputs, clock);
        var card = Render(ui);
        card.WaitForElement(".tasks-today__task");

        // Act
        clock.Advance(TimeSpan.FromHours(7));

        // Assert
        card.WaitForAssertion(() => Assert.Equal(
            ["Last week", "Late yesterday", "Before midnight", "Due today", "After midnight", "Due tomorrow"], Titles(card)));
        Assert.Contains("Overdue", card.FindAll(".tasks-today__task")[3].TextContent);
        Assert.DoesNotContain("Overdue", card.FindAll(".tasks-today__task")[4].TextContent);
        Assert.Equal(1, inputs.Reads);
    }

    [Fact]
    public void OrdersAcrossAccountsAndBoundsTheList()
    {
        // Arrange
        var overdue = Enumerable.Range(1, 9).Select(day => ($"Overdue {day}", (TaskDue?)new DateDue(new(2026, 12, day)), false)).ToArray();
        var inputs = new Inputs(new([
            Source("work", "Work", TaskSourceStatus.Fresh, List("work", "Projects", ("Work today", new DateDue(new(2026, 12, 23)), false))),
            Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal", "Inbox", overdue))
        ], []));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Equal(MaxShown, Titles(card).Length));
        Assert.Equal(overdue.Take(MaxShown).Select(task => task.Item1), Titles(card));
        var more = card.Find("[data-state=tasks-today-more] a");
        Assert.Equal("2 more", more.TextContent);
        Assert.Equal("./tasks", more.GetAttribute("href"));
    }

    [Fact]
    public void GroupsTasksUnderOneLabelPerList()
    {
        // Arrange
        var inputs = new Inputs(new([
            Source("work", "Work", TaskSourceStatus.Fresh, List("work", "Projects",
                ("Work overdue", new DateDue(new(2026, 12, 20)), false), ("Work today", new DateDue(new(2026, 12, 23)), false))),
            Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal", "Inbox",
                ("Personal overdue", new DateDue(new(2026, 12, 21)), false)))
        ], []));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Equal(3, Titles(card).Length));
        var groups = card.FindAll(".tasks-today__group");
        Assert.Equal(["Work · Projects", "Personal · Inbox"],
            groups.Select(group => group.QuerySelector(".tasks-today__source")!.TextContent.Trim()));
        Assert.Equal(["Work overdue", "Work today", "Personal overdue"], Titles(card));
    }

    [Fact]
    public void RendersAReaderLinkWithoutACompleteAction()
    {
        // Arrange
        using var ui = CreateContext(ReaderLinkInputs());

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Single(Titles(card)));
        Assert.Equal("./tasks", card.Find("#tasks-today-title a").GetAttribute("href"));
        Assert.DoesNotContain(card.FindAll("button"), button => button.TextContent.Contains("Complete"));
    }

    [Theory]
    [InlineData(".tasks-today__title", "Send report")]
    [InlineData("button[aria-label='Open Work / Projects in Tasks']", null)]
    public void TasksAndListsNavigateToTheTasksTab(string selector, string? item)
    {
        // Arrange
        using var ui = CreateContext(ReaderLinkInputs());
        var card = Render(ui);
        var link = card.WaitForElement(selector);

        // Act
        link.Click();

        // Assert
        Assert.Equal(new PaneDestination(TasksPaneView.PaneId, "projects", "work", item), Assert.Single(_navigated));
    }

    [Fact]
    public void HiddenTasksPaneHasNoReaderLinksButKeepsAccountRecovery()
    {
        // Arrange
        var inputs = new Inputs(new([Source("work", "Work", TaskSourceStatus.Stale,
            List("work", "Projects", ("Saved task", new DateDue(new(2026, 12, 23)), false)))],
            [new("missing", "Mail only", TasksAccountAccess.Read)]));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui, hiddenPanes: new HashSet<string> { TasksPaneView.PaneId });

        // Assert
        card.WaitForAssertion(() => Assert.Equal(["Saved task"], Titles(card)));
        Assert.Empty(card.FindAll("button"));
        Assert.Equal("./connections/accounts", Assert.Single(card.FindAll("a")).GetAttribute("href"));
    }

    [Fact]
    public void ShowsEachAccountsState()
    {
        // Arrange
        var inputs = new Inputs(new([
            Source("fresh", "Fresh", TaskSourceStatus.Fresh, List("fresh", "Inbox")),
            Source("stale", "Stale", TaskSourceStatus.Stale, List("stale", "Inbox", ("Saved task", new DateDue(new(2026, 12, 20)), false))),
            Source("failed", "Failed", TaskSourceStatus.Unavailable, List("failed", "Inbox", ("Hidden", new DateDue(new(2026, 12, 20)), false))),
            Source("reconnect", "Reconnect", TaskSourceStatus.Reconnect)
        ], [new("missing", "Mail only", TasksAccountAccess.Read)]));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Equal(["Saved task"], Titles(card)));
        Assert.Contains("Stale: Refresh failed", card.Find("[data-state=tasks-today-stale]").TextContent);
        Assert.Contains("Failed: Tasks are unavailable.", card.Find("[data-state=tasks-today-source-unavailable]").TextContent);
        Assert.Equal("./connections/accounts", card.Find("[data-state=tasks-today-reconnect] a").GetAttribute("href"));
        Assert.Contains("Mail only doesn't have Tasks access.", card.Find("[data-state=tasks-today-no-access]").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlySaysNothingIsDueWhenEveryReadSucceeded(bool allSucceeded)
    {
        // Arrange
        var fresh = Source("fresh", "Fresh", TaskSourceStatus.Fresh, List("fresh", "Inbox"));
        var stale = Source("stale", "Stale", TaskSourceStatus.Stale,
            List("stale", "Inbox", ("Saved task", new DateDue(new(2026, 12, 20)), false)));
        var reconnect = Source("reconnect", "Reconnect", TaskSourceStatus.Reconnect);
        var inputs = new Inputs(new([fresh, stale, reconnect], []));
        using var ui = CreateContext(inputs);
        var card = Render(ui);
        card.WaitForElement(".tasks-today__task");
        inputs.Data = new(allSucceeded ? [fresh] : [fresh, reconnect], []);
        var changes = ui.Services.GetRequiredService<FakeOwnerChanges>();

        // Act
        changes.Publish(_owner, TaskChangeTopics.Sources("stale"));

        // Assert
        card.WaitForAssertion(() =>
        {
            Assert.Empty(Titles(card));
            var empty = card.FindAll("[data-state=tasks-today-nothing-due]");
            if (allSucceeded)
                Assert.Contains("Nothing is overdue or due today.", Assert.Single(empty).TextContent);
            else
                Assert.Empty(empty);
        });
    }

    [Fact]
    public void ShowsANeverRefreshedSourceWhoseRefreshFailedAsUnavailable()
    {
        // Arrange
        var inputs = new Inputs(new([Source("new", "New", TaskSourceStatus.NotRefreshed)], []));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui, [new("refresh", "Tasks", "Refresh tasks", WorkItemStatus.Failed, 0, "", Now, [], [], TaskJobKinds.Refresh, "new")]);

        // Assert
        card.WaitForAssertion(() => Assert.Contains("New: Tasks are unavailable.",
            card.Find("[data-state=tasks-today-source-unavailable]").TextContent));
        Assert.Empty(card.FindAll("[data-state=tasks-today-nothing-due]"));
    }

    [Fact]
    public void RendersNothingWithoutASourceOrAnAccessGap()
    {
        // Arrange
        var inputs = new Inputs(new([], []));
        using var ui = CreateContext(inputs);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Equal(1, inputs.Reads));
        Assert.Empty(card.Markup.Trim());
    }

    [Fact]
    public void ShowsAFailedReadInsteadOfAnEmptyList()
    {
        // Arrange
        var inputs = new Inputs(new([], [])) { Failure = new TimeoutException() };
        using var ui = CreateContext(inputs);
        ui.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<Exception>()).Returns(true);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.NotNull(card.Find("[data-state=tasks-today-unavailable]")));
        Assert.Empty(card.FindAll("[data-state=tasks-today-nothing-due]"));
        Assert.Empty(card.FindAll("[data-state=tasks-today-no-sources]"));
    }

    private Inputs DueDateInputs() => new(new([Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal", "Inbox",
        ("Due today", new DateDue(new(2026, 12, 23)), false),
        ("Due tomorrow", new DateDue(new(2026, 12, 24)), false),
        ("Before midnight", new TimedDue(new(2026, 12, 24, 7, 59, 0, TimeSpan.Zero)), false),
        ("After midnight", new TimedDue(new(2026, 12, 24, 8, 0, 0, TimeSpan.Zero)), false),
        ("Late yesterday", new TimedDue(new(2026, 12, 23, 7, 59, 0, TimeSpan.Zero)), false),
        ("Last week", new DateDue(new(2026, 12, 16)), false),
        ("Finished", new DateDue(new(2026, 12, 1)), true),
        ("Someday", null, false)))], []));

    private Inputs ReaderLinkInputs() => new(new([Source("work", "Work", TaskSourceStatus.Fresh,
        List("work", "Projects", ("Send report", new DateDue(new(2026, 12, 23)), false)))], []));

    private BunitContext CreateContext(Inputs inputs, FakeTimeProvider? clock = null)
    {
        var ui = new BunitContext();
        var changes = new FakeOwnerChanges(_owner);
        ui.Services.AddLogging();
        ui.Services.AddSingleton(changes);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.AddCurrentUser();
        ui.Services.AddSingleton<ITasksPaneInputs>(inputs);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton<TimeProvider>(clock ?? new FakeTimeProvider(Now));
        ui.Services.AddSingleton(new AccountPaneProviders(new Dictionary<string, AccountProvider>()));
        ui.Services.AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddSettingsSection<AccountsSection>().AddPaneView<TasksPaneView>();
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/tasks.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
        return ui;
    }

    private IRenderedComponent<TasksTodayCard> Render(BunitContext ui, IReadOnlyList<WorkItemProgress>? jobs = null,
        IReadOnlySet<string>? hiddenPanes = null) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(value => value.Value, new PaneNavigation(new(TasksPaneView.PaneId),
                EventCallback.Factory.Create<PaneDestination>(this, _navigated.Add)))
            .AddChildContent<TasksTodayCard>(card => card.Add(c => c.Context,
                new PaneViewContext(jobs ?? [], null, default, default, OwnerId: _owner) { HiddenPanes = hiddenPanes })))
            .FindComponent<TasksTodayCard>();

    private TaskSourceSnapshot Source(string alias, string name, TaskSourceStatus status, params TaskListSnapshot[] lists) =>
        new(new(_owner, alias, Guid.NewGuid()), name, false, status,
            status is TaskSourceStatus.Fresh or TaskSourceStatus.Stale ? Now : null, lists);

    private static TaskListSnapshot List(string alias, string name, params (string Title, TaskDue? Due, bool Completed)[] items)
    {
        var key = new TaskListKey(alias, name.ToLowerInvariant());
        return new(new(key, name), items.Select(item => new TaskItem(new(key, item.Title),
            new(item.Title, null, item.Due), item.Completed, "v1")).ToArray());
    }

    private static string[] Titles(IRenderedComponent<TasksTodayCard> card) =>
        card.FindAll(".tasks-today__title").Select(element => element.TextContent.Trim()).ToArray();

    private sealed class Inputs(TasksPaneData data) : ITasksPaneInputs
    {
        public TasksPaneData Data { get; set; } = data;
        public Exception? Failure { get; init; }
        public int Reads { get; private set; }

        public Task<TasksPaneData> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Failure is { } failure ? Task.FromException<TasksPaneData>(failure) : Task.FromResult(Data);
        }
    }
}
