using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Workstreams;

[Trait("Category", "Unit")]
public sealed class TasksTabTests
{
    [Fact]
    public async Task TheTasksPaneShowsTheInFlightCountJobFiltersJobListAndAnEmptyDetail()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var rendered = Render(ui, [Job("queued", WorkItemStatus.Queued), Job("done", WorkItemStatus.Completed)]);

        // Assert
        Assert.Equal("1 in flight", rendered.Shell().Badge);
        Assert.Equal("Job filters", rendered.Find("[aria-label='Views and filters'] nav.pane-rail").GetAttribute("aria-label"));
        Assert.NotNull(rendered.Find("[aria-label='Main content'] [aria-label=Jobs]"));
        Assert.Equal(["Job queued", "Job done"], Titles(rendered));
        Assert.NotNull(rendered.Find("[aria-label=Details] [data-state=no-selection]"));
        Assert.Empty(rendered.FindAll(".pane-layout__main button:not(.job-row)"));
    }

    [Fact]
    public async Task RowsShowEachJobStateAndProgressWithoutActions()
    {
        await using var ui = new BunitContext();
        WorkItemProgress[] items =
        [
            Job("queued", WorkItemStatus.Queued),
            Job("running", WorkItemStatus.Running, percent: 40) with { CancelRequested = true },
            Job("done", WorkItemStatus.Completed, percent: 100),
            Job("failed", WorkItemStatus.Failed) with { ReplaySafe = true },
            Job("reconnect", WorkItemStatus.Reconnect) with { ReplaySafe = true },
        ];

        var rendered = Render(ui, items);

        Assert.Equal(
            [("Queued", "test · 0% complete"), ("Running", "test · 40% complete"), ("Completed", "test · 100% complete"),
             ("Failed", "test · 0% complete"), ("Reconnect", "test · 0% complete")],
            rendered.FindAll(".job-row").Select(row => (
                row.QuerySelector(".status-chip")!.TextContent,
                row.QuerySelector(".job-row__facts")!.TextContent)).ToArray());
    }

    [Theory]
    [InlineData(0, new[] { "Cancel job" })]
    [InlineData(1, new string[0])]
    [InlineData(2, new string[0])]
    [InlineData(3, new[] { "Retry" })]
    [InlineData(4, new string[0])]
    [InlineData(5, new[] { "Retry" })]
    public async Task SelectingAJobShowsOnlyTheActionsItAllowsInTheDetail(int index, string[] actions)
    {
        await using var ui = new BunitContext();
        WorkItemProgress[] items =
        [
            Job("queued", WorkItemStatus.Queued),
            Job("running", WorkItemStatus.Running, percent: 40) with { CancelRequested = true },
            Job("done", WorkItemStatus.Completed, percent: 100) with { SuccessfulSteps = 3, FailedSteps = 1 },
            Job("failed", WorkItemStatus.Failed) with { ReplaySafe = true },
            Job("unsafe", WorkItemStatus.Failed),
            Job("reconnect", WorkItemStatus.Reconnect) with { ReplaySafe = true },
        ];
        var rendered = Render(ui, items);

        await rendered.FindAll(".job-row")[index].ClickAsync(new());

        Assert.Equal("true", rendered.FindAll(".job-row")[index].GetAttribute("aria-current"));
        Assert.Equal(items[index].Title, rendered.Find(".pane-detail h3").TextContent);
        Assert.Equal(actions, rendered.FindAll(".pane-detail__actions button, .action-confirmation button")
            .Select(button => button.TextContent).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NarrowJobLinkOpensItsDetailAndBackKeepsTheSelectedJob(bool initiallyLoaded)
    {
        await using var ui = new BunitContext();
        var layout = ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js");
        layout.Setup<bool>("openDetail", _ => true).SetResult(true);
        layout.Setup<bool>("hasSelection", _ => true).SetResult(true);
        layout.SetupVoid("focusDetail", _ => true).SetVoidResult();
        layout.SetupVoid("restoreList", _ => true).SetVoidResult();
        var queued = Job("queued", WorkItemStatus.Queued);
        var running = Job("running", WorkItemStatus.Running, percent: 45);
        var context = new PaneViewContext(initiallyLoaded ? [queued, running] : [queued], null, default, default);
        var tab = ui.Render<TasksTab>(parameters => parameters
            .Add(t => t.Title, "Queue")
            .Add(t => t.Context, context)
            .AddCascadingValue(new PaneNavigation(new PaneDestination("workstreams", ItemId: running.Id), default)));

        if (!initiallyLoaded)
        {
            Assert.Contains("This job is unavailable.", tab.Markup);
            tab.Render(parameters => parameters.Add(t => t.Context, context with { WorkItems = [queued, running] }));
        }

        Assert.Equal("detail", tab.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Equal(running.Title, tab.Find(".pane-detail h3").TextContent);
        Assert.Contains("45% complete", tab.Find(".pane-detail__meta").TextContent);
        tab.Find(".pane-layout__back").Click();

        Assert.Equal("list", tab.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Equal(running.Title, tab.Find(".job-row[aria-current=true] .job-row__title").TextContent);
        Assert.Single(layout.Invocations, call => call.Identifier == "restoreList");

        tab.Render(parameters => parameters.Add(t => t.Context, context with { WorkItems = [queued, running with { PercentComplete = 50 }] }));
        Assert.Equal("list", tab.Find(".pane-layout__grid").GetAttribute("data-view"));
    }

    [Fact]
    public async Task SelectingAnotherJobSupersedesAPendingJobLink()
    {
        await using var ui = new BunitContext();
        var layout = ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js");
        layout.Setup<bool>("openDetail", _ => true).SetResult(true);
        layout.Setup<bool>("hasSelection", _ => true).SetResult(true);
        layout.SetupVoid("focusDetail", _ => true).SetVoidResult();
        layout.SetupVoid("restoreList", _ => true).SetVoidResult();
        var queued = Job("queued", WorkItemStatus.Queued);
        var linked = Job("linked", WorkItemStatus.Running);
        var context = new PaneViewContext([queued], null, default, default);
        var tab = ui.Render<TasksTab>(parameters => parameters
            .Add(t => t.Context, context)
            .AddCascadingValue(new PaneNavigation(new PaneDestination("workstreams", ItemId: linked.Id), default)));

        tab.Find(".job-row").Click();
        Assert.Equal(queued.Title, tab.Find(".pane-detail h3").TextContent);
        tab.Find(".pane-layout__back").Click();
        tab.Render(parameters => parameters.Add(t => t.Context, context with { WorkItems = [queued, linked] }));

        Assert.Equal("list", tab.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Equal(queued.Title, tab.Find(".job-row[aria-current=true] .job-row__title").TextContent);
    }

    [Fact]
    public async Task DeepLinkReadsOutsideTheListAndDiscardsAnObsoleteRead()
    {
        await using var ui = new BunitContext();
        var layout = ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js");
        layout.Setup<bool>("openDetail", _ => true).SetResult(false);
        var first = Job("first", WorkItemStatus.Completed);
        var saved = Job("saved", WorkItemStatus.Completed);
        var late = new TaskCompletionSource<WorkItemProgress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = CancellationToken.None;
        var context = new PaneViewContext([], null, default, default)
        {
            ReadJob = (id, ct) =>
            {
                if (id != first.Id)
                    return Task.FromResult(id == saved.Id ? saved : null);
                firstRead = ct;
                return late.Task;
            }
        };

        var tab = ui.Render<CascadingValue<PaneNavigation>>(p => SetSelection(p, first.Id));
        Assert.Contains("Loading job", tab.Markup);

        tab.Render(p => SetSelection(p, saved.Id));
        Assert.True(firstRead.IsCancellationRequested);
        Assert.Equal(saved.Title, tab.Find(".pane-detail h3").TextContent);
        Assert.Contains("No jobs yet.", tab.Markup);

        var controller = tab.FindComponent<TasksTab>();
        var renderCount = controller.RenderCount;
        late.SetResult(first);
        controller.WaitForState(() => controller.RenderCount > renderCount);
        Assert.Equal(saved.Title, tab.Find(".pane-detail h3").TextContent);

        tab.Render(p => SetSelection(p, "missing"));
        Assert.Contains("This job is unavailable.", tab.Markup);
        Assert.Empty(tab.FindAll(".pane-detail__actions button, .action-confirmation button"));
        Assert.DoesNotContain(saved.Title, tab.Markup);

        tab.Render(p => SetSelection(p, null));
        Assert.NotNull(tab.Find("[data-state=no-selection]"));

        void SetSelection(
            ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, string? id) =>
            parameters.Add(c => c.Value, new PaneNavigation(new PaneDestination("workstreams", ItemId: id), default))
                .AddChildContent<TasksTab>(child => child.Add(t => t.Context, context));
    }

    [Fact]
    public async Task DetailShowsMessageStepsSummariesAndRecommendations()
    {
        await using var ui = new BunitContext();
        var item = Job("r1", WorkItemStatus.Running) with
        {
            SuccessfulSteps = 3,
            FailedSteps = 1,
            Summaries = [new TabSummary("s1", "Inbox", "12 messages synced")],
            Recommendations = [new RecommendationItem("rec1", "Archive", "5 newsletters")],
        };
        var rendered = Render(ui, [item]);

        await rendered.Find(".job-row").ClickAsync(new());

        Assert.Equal("Message r1", rendered.Find(".job-detail__message").TextContent);
        Assert.Equal("3 succeeded · 1 failed", rendered.Find(".job-detail__steps").TextContent);
        Assert.Equal("12 messages synced", rendered.Find("[aria-label=Summaries] li").TextContent);
        Assert.Equal("Archive: 5 newsletters", rendered.Find("[aria-label=Recommendations] li").TextContent);
    }

    [Fact]
    public async Task DetailShowsSavedCardsInPlaceOfTheirListsAndFallsBackForInvalidCards()
    {
        await using var ui = new BunitContext();
        var item = Job("r1", WorkItemStatus.Completed) with
        {
            Summaries = [new TabSummary("s1", "Inbox", "12 messages synced")],
            Recommendations =
            [
                new RecommendationItem("rec1", "Archive", "5 newsletters") { CardJson = JobCards.Json("Archive") },
                new RecommendationItem("rec2", "Reply", "Confirm the date") { CardJson = JobCards.Invalid },
                new RecommendationItem("rec3", "Review", "Saved before cards"),
            ],
            ResultCardJson = JobCards.Json("Synced"),
        };
        var rendered = Render(ui, [item]);

        await rendered.Find(".job-row").ClickAsync(new());

        Assert.Empty(rendered.FindAll("[aria-label=Summaries]"));
        Assert.Equal("Synced", rendered.Find("[aria-label=Result] .adaptive-card h3").TextContent);
        var recommendations = rendered.FindAll("[aria-label=Recommendations] li");
        Assert.Contains("Archive", recommendations[0].QuerySelector(".adaptive-card")!.TextContent);
        Assert.Equal(["Reply: Confirm the date", "Review: Saved before cards"], recommendations.Skip(1).Select(li => li.TextContent));
        // Without a registered handler, submit actions stay disabled.
        Assert.All(rendered.FindAll(".card-actions button"), button => Assert.True(button.HasAttribute("disabled")));

        rendered.Render(parameters => parameters.Add(tab => tab.Context,
            new PaneViewContext([item with { ResultCardJson = JobCards.Invalid }], null, default, default)));
        Assert.Equal("12 messages synced", rendered.Find("[aria-label=Summaries] li").TextContent);
        Assert.Empty(rendered.FindAll("[aria-label=Result]"));
    }

    [Fact]
    public async Task DetailCardActionsRunOnlyThroughTheRegisteredVerbHandler()
    {
        var owner = Guid.NewGuid();
        await using var ui = new BunitContext();
        var handler = JobCards.AddHandler(ui, owner);
        ui.Services.AddSingleton<IOwnerChanges>(new FakeOwnerChanges(owner));
        ui.AddCurrentUser();
        var item = Job("r1", WorkItemStatus.Completed) with
        {
            Recommendations =
            [
                new RecommendationItem("rec1", "Archive", "5 newsletters") { CardJson = JobCards.Json("Archive") },
                new RecommendationItem("rec2", "Delete", "Old mail") { CardJson = JobCards.Json("Delete", "test.unregistered") },
            ],
        };
        var rendered = Render(ui, new PaneViewContext([item], null, default, default, OwnerId: owner));
        await rendered.Find(".job-row").ClickAsync(new());

        Assert.True(rendered.FindAll(".card-actions button")[1].HasAttribute("disabled"));
        await rendered.FindAll(".card-actions button")[0].ClickAsync(new());

        var request = Assert.Single(handler.Requests);
        Assert.Equal((JobCards.Verb, "Archive"), (request.Verb, request.Data["id"]));
        Assert.Equal("Followed up on Archive", rendered.Find(".card-action-status").TextContent);
    }

    [Fact]
    public async Task SelectedJobShowsNewLogEntriesEvenWhenItsProgressHasNotChanged()
    {
        await using var ui = new BunitContext();
        var running = Job("running", WorkItemStatus.Running);
        var other = Job("other", WorkItemStatus.Failed);
        var entries = new List<JobLogEntry> { new(running.UpdatedAt, 1, "Information", "Started.") };
        var reads = new List<string>();
        var context = new PaneViewContext([running, other], null, default, default, ReadJobLog: (id, _) =>
        {
            reads.Add(id);
            return Task.FromResult<IReadOnlyList<JobLogEntry>?>(id == running.Id ? entries.ToArray() : []);
        });
        var rendered = Render(ui, context);

        Assert.Empty(reads);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());
        Assert.Contains("Started.", rendered.Find("[role=log]").TextContent);

        entries.Add(new(running.UpdatedAt, 1, "Warning", "Microsoft returned HTTP 503."));
        rendered.Render(parameters => parameters.Add(tab => tab.Context, context with { WorkItems = [running, other] }));
        Assert.Contains("Microsoft returned HTTP 503.", rendered.Find("[role=log]").TextContent);
        Assert.All(reads, id => Assert.Equal(running.Id, id));

        await rendered.FindAll(".job-row")[1].ClickAsync(new());
        Assert.Equal(other.Id, reads[^1]);
        Assert.Empty(rendered.FindAll("[role=log]"));
        Assert.Contains("No recent log entries.", rendered.Find(".job-log").TextContent);
    }

    [Fact]
    public async Task SelectedJobRereadsItsLogWhenTheOwnersJobsChange()
    {
        var owner = Guid.NewGuid();
        var changes = new FakeOwnerChanges(owner);
        await using var ui = new BunitContext();
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.AddCurrentUser();
        var running = Job("running", WorkItemStatus.Running);
        var entries = new List<JobLogEntry> { new(running.UpdatedAt, 1, "Information", "Started.") };
        var context = new PaneViewContext([running], null, default, default,
            ReadJobLog: (_, _) => Task.FromResult<IReadOnlyList<JobLogEntry>?>(entries.ToArray()), OwnerId: owner);
        var rendered = Render(ui, context);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        // A new log entry doesn't change the job's progress, so the dashboard doesn't re-render; the jobs topic still fires.
        entries.Add(new(running.UpdatedAt, 1, "Warning", "Microsoft returned HTTP 503."));
        await rendered.InvokeAsync(() => changes.Publish(Guid.NewGuid(), ChangeTopic.Jobs));
        Assert.DoesNotContain("HTTP 503", rendered.Find("[role=log]").TextContent);
        await rendered.InvokeAsync(() => changes.Publish(owner, ChangeTopic.Jobs));
        Assert.Contains("Microsoft returned HTTP 503.", rendered.Find("[role=log]").TextContent);
    }

    [Fact]
    public async Task JobLogAnnouncesLoadingFailureAndRecovery()
    {
        await using var ui = new BunitContext();
        var item = Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) => ++reads == 1
            ? pending.Task
            : Task.FromResult<IReadOnlyList<JobLogEntry>?>([]);
        var rendered = ui.Render<JobLog>(parameters => parameters.Add(log => log.Item, item).Add(log => log.Read, Read));

        Assert.Equal("Loading job log…", rendered.Find("[role=status]").TextContent);
        pending.SetResult(null);
        rendered.WaitForAssertion(() => Assert.Equal("The job log is temporarily unavailable.", rendered.Find("[role=status]").TextContent));

        rendered.Render(parameters => parameters.Add(log => log.Item, item));
        Assert.Equal("Waiting for log entries…", rendered.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task CancelAndRetryInvokeTheSuppliedCallbacksWithTheirJob()
    {
        await using var ui = new BunitContext();
        var cancelled = new List<string>();
        var retried = new List<string>();
        var receiver = new object();
        var context = new PaneViewContext(
            [Job("q1", WorkItemStatus.Queued), Job("f1", WorkItemStatus.Failed) with { ReplaySafe = true }],
            null,
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => cancelled.Add(item.Id)),
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => retried.Add(item.Id)));
        var rendered = Render(ui, context);

        await rendered.FindAll(".job-row")[0].ClickAsync(new());
        await rendered.Find(".action-confirmation button").ClickAsync(new());
        Assert.Empty(cancelled);
        await rendered.Find(".action-confirmation__actions button[data-action=destructive]").ClickAsync(new());
        await rendered.FindAll(".job-row")[1].ClickAsync(new());
        await rendered.Find(".pane-detail__actions button").ClickAsync(new());

        Assert.Equal(["q1"], cancelled);
        Assert.Equal(["f1"], retried);
    }

    [Fact]
    public async Task RailFiltersTheListWithoutClearingTheSelectedJob()
    {
        await using var ui = new BunitContext();
        var rendered = Render(ui,
        [
            Job("q", WorkItemStatus.Queued), Job("r", WorkItemStatus.Running), Job("f", WorkItemStatus.Failed),
            Job("x", WorkItemStatus.Reconnect), Job("c", WorkItemStatus.Completed), Job("k", WorkItemStatus.Cancelled),
        ]);
        Assert.Equal(
            [("All jobs", "6"), ("Active", "2"), ("Needs attention", "2"), ("Finished", "2")],
            rendered.FindAll(".pane-rail-item").Select(item => (
                item.QuerySelector(".pane-rail-item__text")!.TextContent,
                item.QuerySelector(".pane-rail-item__count")!.TextContent)).ToArray());
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        await Rail(rendered, "Needs attention").ClickAsync(new());

        Assert.Equal("page", Rail(rendered, "Needs attention").GetAttribute("aria-current"));
        Assert.Equal(["Job f", "Job x"], Titles(rendered));
        Assert.Equal("Job q", rendered.Find(".pane-detail h3").TextContent);

        await Rail(rendered, "Finished").ClickAsync(new());
        Assert.Equal(["Job c", "Job k"], Titles(rendered));
    }

    [Fact]
    public async Task AFilterWithoutMatchingJobsShowsAnEmptyState()
    {
        // Arrange
        await using var ui = new BunitContext();
        var rendered = Render(ui, [Job("c", WorkItemStatus.Completed)]);

        // Act
        await Rail(rendered, "Active").ClickAsync(new());

        // Assert
        Assert.Equal("No jobs in Active.", rendered.Find("[data-state=no-jobs]").TextContent.Trim());
    }

    [Fact]
    public async Task TheTasksPaneShowsAnEmptyStateWithoutJobs()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var empty = Render(ui, []);

        // Assert
        Assert.Equal("0 in flight", empty.Shell().Badge);
        Assert.Equal("No jobs yet.", empty.Find("[data-state=no-jobs]").TextContent.Trim());
        Assert.Empty(empty.FindAll(".job-row"));
    }

    [Fact]
    public async Task DescriptorKeepsTheLegacyPaneIdAndComposesQueueAsAControlPage()
    {
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<TasksPaneView>();

        var tab = Assert.Single(ui.Services.GetRequiredService<PaneViewManager>()
            .Compose(new PaneViewContext([Job("r1", WorkItemStatus.Running)], null, default, default)));

        Assert.Equal(("workstreams", "Queue", "✓"), (tab.Id, tab.Title, tab.Icon));
        Assert.Equal(PaneGroup.Manage, tab.Group);
        var page = tab.ControlPage;
        var rendered = ui.Render(page.Content(page.Context));
        Assert.Equal("Queue", rendered.Find("h2").TextContent.Trim());
        Assert.Equal("Job r1", Assert.Single(rendered.FindAll(".job-row__title")).TextContent);
    }

    private static IRenderedComponent<TasksTab> Render(BunitContext ui, WorkItemProgress[] items) =>
        Render(ui, new PaneViewContext(items, null, default, default));

    private static IRenderedComponent<TasksTab> Render(BunitContext ui, PaneViewContext context)
    {
        // A wide pane: list and detail stay side by side.
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        return ui.Render<TasksTab>(parameters => parameters.Add(tab => tab.Title, "Queue").Add(tab => tab.Context, context));
    }

    private static string[] Titles(IRenderedComponent<TasksTab> rendered) =>
        rendered.FindAll(".job-row__title").Select(title => title.TextContent).ToArray();

    private static AngleSharp.Dom.IElement Rail(IRenderedComponent<TasksTab> rendered, string text) =>
        rendered.FindAll(".pane-rail-item").Single(item => item.QuerySelector(".pane-rail-item__text")!.TextContent == text);

    internal static WorkItemProgress Job(string id, WorkItemStatus status, int percent = 0) =>
        new(id, "test", $"Job {id}", status, percent, $"Message {id}", DateTimeOffset.UnixEpoch, [], []);
}
