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
        Assert.Equal(PaneRegion.Rail, rendered.RegionOf("job-filters"));
        Assert.NotNull(rendered.Find("nav[aria-label='Job filters']"));
        Assert.Equal(["jobs"], rendered.RegionControlIds(PaneRegion.Main));
        Assert.Equal(["Job queued", "Job done"], Titles(rendered));
        Assert.Empty(rendered.FindAll("[aria-label=Jobs] button:not(.job-row)"));
        Assert.Equal(PaneRegion.Detail, rendered.RegionOf("job-detail"));
        Assert.NotNull(rendered.Find("[data-state=no-selection]"));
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
        // Arrange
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

        // Act
        await rendered.FindAll(".job-row")[index].ClickAsync(new());

        // Assert
        Assert.Equal("true", rendered.FindAll(".job-row")[index].GetAttribute("aria-current"));
        Assert.Equal(items[index].Title, rendered.DetailHeading().TextContent);
        Assert.Equal(actions, rendered.FindAll(JobActions + " button, .action-confirmation button")
            .Select(button => button.TextContent).ToArray());
        Assert.Equal(1, rendered.Shell().DetailRequest);
    }

    [Fact]
    public async Task AJobLinkOpensTheLinkedJobsDetailWithItsProgress()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var tab = RenderLinked(ui, [LinkQueued, LinkRunning], LinkRunning.Id);

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal("Back to jobs", tab.Shell().BackLabel);
        Assert.Equal(LinkRunning.Title, tab.DetailHeading().TextContent);
        Assert.Contains("45% complete", tab.DetailHeader().TextContent);
        Assert.Equal(LinkRunning.Title, tab.Find(".job-row[aria-current=true] .job-row__title").TextContent);
    }

    [Fact]
    public async Task AJobLinkToAJobThatHasNotLoadedYetShowsItAsUnavailable()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var tab = RenderLinked(ui, [LinkQueued], LinkRunning.Id);

        // Assert
        Assert.Contains("This job is unavailable.", tab.Markup);
        Assert.Equal(1, tab.Shell().DetailRequest);
    }

    [Fact]
    public async Task AJobLinkShowsItsJobOnceItLoads()
    {
        // Arrange
        await using var ui = new BunitContext();
        var tab = RenderLinked(ui, [LinkQueued], LinkRunning.Id);

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([LinkQueued, LinkRunning], null, default, default)));

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal(LinkRunning.Title, tab.DetailHeading().TextContent);
        Assert.Contains("45% complete", tab.DetailHeader().TextContent);
    }

    [Fact]
    public async Task LaterJobUpdatesKeepTheLinkedJobSelectedWithoutReopeningItsDetail()
    {
        // Arrange
        await using var ui = new BunitContext();
        var tab = RenderLinked(ui, [LinkQueued, LinkRunning], LinkRunning.Id);
        await tab.GoBackAsync();

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([LinkQueued, LinkRunning with { PercentComplete = 50 }], null, default, default)));

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal(LinkRunning.Title, tab.Find(".job-row[aria-current=true] .job-row__title").TextContent);
    }

    [Fact]
    public async Task SelectingAnotherJobSupersedesAPendingJobLink()
    {
        // Arrange
        await using var ui = new BunitContext();
        var linked = Job("linked", WorkItemStatus.Running);
        var tab = RenderLinked(ui, [LinkQueued], linked.Id);
        tab.Find(".job-row").Click();
        var request = tab.Shell().DetailRequest;
        await tab.GoBackAsync();

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([LinkQueued, linked], null, default, default)));

        // Assert
        Assert.Equal(request, tab.Shell().DetailRequest);
        Assert.Equal(LinkQueued.Title, tab.Find(".job-row[aria-current=true] .job-row__title").TextContent);
        Assert.Equal(LinkQueued.Title, tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task ADeepLinkShowsThatItIsLoadingTheJob()
    {
        // Arrange
        await using var ui = new BunitContext();
        var reads = new DeepLinkReads();

        // Act
        var tab = reads.Render(ui, reads.First.Id);

        // Assert
        Assert.Contains("Loading job", tab.Markup);
    }

    [Fact]
    public async Task ADeepLinkReadsAJobOutsideTheListAndCancelsTheObsoleteRead()
    {
        // Arrange
        await using var ui = new BunitContext();
        var reads = new DeepLinkReads();
        var tab = reads.Render(ui, reads.First.Id);

        // Act
        tab.Render(p => reads.Select(p, reads.Saved.Id));

        // Assert
        Assert.True(reads.FirstRead.IsCancellationRequested);
        Assert.Equal(reads.Saved.Title, tab.DetailHeading().TextContent);
        Assert.Contains("No jobs yet.", tab.Markup);
    }

    [Fact]
    public async Task AnObsoleteDeepLinkReadThatFinishesLateIsDiscarded()
    {
        // Arrange
        await using var ui = new BunitContext();
        var reads = new DeepLinkReads();
        var tab = reads.Render(ui, reads.First.Id);
        tab.Render(p => reads.Select(p, reads.Saved.Id));
        var controller = tab.FindComponent<TasksTab>();
        var renderCount = controller.RenderCount;

        // Act
        reads.Late.SetResult(reads.First);

        // Assert
        controller.WaitForState(() => controller.RenderCount > renderCount);
        Assert.Equal(reads.Saved.Title, tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task ADeepLinkToAMissingJobShowsItAsUnavailableWithoutActions()
    {
        // Arrange
        await using var ui = new BunitContext();
        var reads = new DeepLinkReads();
        var tab = reads.Render(ui, reads.Saved.Id);

        // Act
        tab.Render(p => reads.Select(p, "missing"));

        // Assert
        Assert.Contains("This job is unavailable.", tab.Markup);
        Assert.Empty(tab.FindAll(JobActions + " button, .action-confirmation button"));
        Assert.DoesNotContain(reads.Saved.Title, tab.Markup);
    }

    [Fact]
    public async Task ClearingTheDeepLinkAsksForASelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var reads = new DeepLinkReads();
        var tab = reads.Render(ui, reads.Saved.Id);

        // Act
        tab.Render(p => reads.Select(p, null));

        // Assert
        Assert.NotNull(tab.Find("[data-state=no-selection]"));
        Assert.Equal(0, tab.FindComponent<TasksTab>().Shell().DetailRequest);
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
    public async Task CancellingAJobAsksForConfirmationBeforeInvokingTheCallback()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (rendered, cancelled, _) = RenderCancellable(ui);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        // Act
        await rendered.Find(".action-confirmation button").ClickAsync(new());

        // Assert
        Assert.Empty(cancelled);
        Assert.NotNull(rendered.Find(".action-confirmation__actions button[data-action=destructive]"));
    }

    [Fact]
    public async Task ConfirmingCancellationInvokesTheCancelCallbackWithItsJob()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (rendered, cancelled, retried) = RenderCancellable(ui);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());
        await rendered.Find(".action-confirmation button").ClickAsync(new());

        // Act
        await rendered.Find(".action-confirmation__actions button[data-action=destructive]").ClickAsync(new());

        // Assert
        Assert.Equal(["q1"], cancelled);
        Assert.Empty(retried);
    }

    [Fact]
    public async Task RetryingAFailedJobInvokesTheRetryCallbackWithItsJob()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (rendered, cancelled, retried) = RenderCancellable(ui);
        await rendered.FindAll(".job-row")[1].ClickAsync(new());

        // Act
        await rendered.Find(JobActions + " button").ClickAsync(new());

        // Assert
        Assert.Equal(["f1"], retried);
        Assert.Empty(cancelled);
    }

    [Fact]
    public async Task RailCountsTheJobsInEachFilter()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var rendered = RenderEveryStatus(ui);

        // Assert
        Assert.Equal(
            [("All jobs", "6"), ("Active", "2"), ("Needs attention", "2"), ("Finished", "2")],
            rendered.RailItems().Select(item => (item.RailText(), item.RailCount())).ToArray());
        Assert.Equal("All jobs", rendered.Shell().RailSummary);
    }

    [Fact]
    public async Task RailFiltersTheListWithoutClearingTheSelectedJob()
    {
        // Arrange
        await using var ui = new BunitContext();
        var rendered = RenderEveryStatus(ui);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        // Act
        await rendered.RailItem("Needs attention").ClickAsync(new());

        // Assert
        Assert.Equal("page", rendered.RailItem("Needs attention").GetAttribute("aria-current"));
        Assert.Equal("Needs attention", rendered.Shell().RailSummary);
        Assert.Equal(["Job f", "Job x"], Titles(rendered));
        Assert.Equal("Job q", rendered.DetailHeading().TextContent);
    }

    [Fact]
    public async Task TheFinishedFilterListsCompletedAndCancelledJobs()
    {
        // Arrange
        await using var ui = new BunitContext();
        var rendered = RenderEveryStatus(ui);

        // Act
        await rendered.RailItem("Finished").ClickAsync(new());

        // Assert
        Assert.Equal(["Job c", "Job k"], Titles(rendered));
    }

    [Fact]
    public async Task AFilterWithoutMatchingJobsShowsAnEmptyState()
    {
        // Arrange
        await using var ui = new BunitContext();
        var rendered = Render(ui, [Job("c", WorkItemStatus.Completed)]);

        // Act
        await rendered.RailItem("Active").ClickAsync(new());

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

    private const string JobActions = "[role=toolbar][aria-label='Job actions']";
    private static readonly WorkItemProgress LinkQueued = Job("queued", WorkItemStatus.Queued);
    private static readonly WorkItemProgress LinkRunning = Job("running", WorkItemStatus.Running, percent: 45);

    private static IRenderedComponent<TasksTab> Render(BunitContext ui, PaneViewContext context)
    {
        // The shell's layout script answers as a wide pane, so the list and detail stay side by side.
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        return ui.Render<TasksTab>(parameters => parameters.Add(tab => tab.Title, "Queue").Add(tab => tab.Context, context));
    }

    private static IRenderedComponent<TasksTab> RenderLinked(BunitContext ui, WorkItemProgress[] items, string id)
    {
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        return ui.Render<TasksTab>(parameters => parameters
            .Add(t => t.Title, "Queue")
            .Add(t => t.Context, new PaneViewContext(items, null, default, default))
            .AddCascadingValue(new PaneNavigation(new PaneDestination("workstreams", ItemId: id), default)));
    }

    private static IRenderedComponent<TasksTab> RenderEveryStatus(BunitContext ui) => Render(ui,
    [
        Job("q", WorkItemStatus.Queued), Job("r", WorkItemStatus.Running), Job("f", WorkItemStatus.Failed),
        Job("x", WorkItemStatus.Reconnect), Job("c", WorkItemStatus.Completed), Job("k", WorkItemStatus.Cancelled),
    ]);

    private static (IRenderedComponent<TasksTab> Rendered, List<string> Cancelled, List<string> Retried) RenderCancellable(BunitContext ui)
    {
        var cancelled = new List<string>();
        var retried = new List<string>();
        var receiver = new object();
        var context = new PaneViewContext(
            [Job("q1", WorkItemStatus.Queued), Job("f1", WorkItemStatus.Failed) with { ReplaySafe = true }],
            null,
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => cancelled.Add(item.Id)),
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => retried.Add(item.Id)));
        return (Render(ui, context), cancelled, retried);
    }

    private static string[] Titles(IRenderedComponent<TasksTab> rendered) =>
        rendered.FindAll(".job-row__title").Select(title => title.TextContent).ToArray();

    private sealed class DeepLinkReads
    {
        public WorkItemProgress First { get; } = Job("first", WorkItemStatus.Completed);
        public WorkItemProgress Saved { get; } = Job("saved", WorkItemStatus.Completed);
        public TaskCompletionSource<WorkItemProgress?> Late { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken FirstRead { get; private set; }

        private readonly PaneViewContext _context;

        public DeepLinkReads() => _context = new([], null, default, default)
        {
            ReadJob = (id, ct) =>
            {
                if (id != First.Id)
                    return Task.FromResult(id == Saved.Id ? Saved : null);
                FirstRead = ct;
                return Late.Task;
            }
        };

        public IRenderedComponent<CascadingValue<PaneNavigation>> Render(BunitContext ui, string? id)
        {
            ui.JSInterop.Mode = JSRuntimeMode.Loose;
            return ui.Render<CascadingValue<PaneNavigation>>(p => Select(p, id));
        }

        public void Select(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, string? id) =>
            parameters.Add(c => c.Value, new PaneNavigation(new PaneDestination("workstreams", ItemId: id), default))
                .AddChildContent<TasksTab>(child => child.Add(t => t.Context, _context));
    }

    internal static WorkItemProgress Job(string id, WorkItemStatus status, int percent = 0) =>
        new(id, "test", $"Job {id}", status, percent, $"Message {id}", DateTimeOffset.UnixEpoch, [], []);
}
