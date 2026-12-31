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
        // Arrange
        await using var ui = new BunitContext();
        WorkItemProgress[] items =
        [
            Job("queued", WorkItemStatus.Queued),
            Job("running", WorkItemStatus.Running, percent: 40) with { CancelRequested = true },
            Job("done", WorkItemStatus.Completed, percent: 100),
            Job("failed", WorkItemStatus.Failed) with { ReplaySafe = true },
            Job("reconnect", WorkItemStatus.Reconnect) with { ReplaySafe = true },
        ];

        // Act
        var rendered = Render(ui, items);

        // Assert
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
        controller.WaitForState(() => controller.RenderCount > renderCount);

        // Assert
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
        // Arrange
        await using var ui = new BunitContext();
        var item = Job("r1", WorkItemStatus.Running) with
        {
            SuccessfulSteps = 3,
            FailedSteps = 1,
            Summaries = [new TabSummary("s1", "Inbox", "12 messages synced")],
            Recommendations = [new RecommendationItem("rec1", "Archive", "5 newsletters")],
        };
        var rendered = Render(ui, [item]);

        // Act
        await rendered.Find(".job-row").ClickAsync(new());

        // Assert
        Assert.Equal("Message r1", rendered.Find(".job-detail__message").TextContent);
        Assert.Equal("3 succeeded · 1 failed", rendered.Find(".job-detail__steps").TextContent);
        Assert.Equal("12 messages synced", rendered.Find("[aria-label=Summaries] li").TextContent);
        Assert.Equal("Archive: 5 newsletters", rendered.Find("[aria-label=Recommendations] li").TextContent);
    }

    [Fact]
    public async Task SelectingAJobShowsItsSavedCardsAndFallsBackForRecommendationsWithoutValidCards()
    {
        // Arrange
        await using var ui = new BunitContext();
        var rendered = Render(ui, [JobWithSavedCards()]);

        // Act
        await rendered.Find(".job-row").ClickAsync(new());

        // Assert
        Assert.Empty(rendered.FindAll("[aria-label=Summaries]"));
        Assert.Equal("Synced", rendered.Find("[aria-label=Result] .adaptive-card h3").TextContent);
        var recommendations = rendered.FindAll("[aria-label=Recommendations] li");
        Assert.Contains("Archive", recommendations[0].QuerySelector(".adaptive-card")!.TextContent);
        Assert.Equal(["Reply: Confirm the date", "Review: Saved before cards"], recommendations.Skip(1).Select(li => li.TextContent));
        // Without a registered handler, submit actions stay disabled.
        var buttons = rendered.FindAll(".card-actions button");
        Assert.NotEmpty(buttons);
        Assert.All(buttons, button => Assert.True(button.HasAttribute("disabled")));
    }

    [Fact]
    public async Task UpdatingASelectedJobWithAnInvalidResultCardRestoresItsSummaries()
    {
        // Arrange
        await using var ui = new BunitContext();
        var item = JobWithSavedCards();
        var rendered = Render(ui, [item]);
        await rendered.Find(".job-row").ClickAsync(new());

        // Act
        rendered.Render(parameters => parameters.Add(tab => tab.Context,
            new PaneViewContext([item with { ResultCardJson = JobCards.Invalid }], null, default, default)));

        // Assert
        Assert.Equal("12 messages synced", rendered.Find("[aria-label=Summaries] li").TextContent);
        Assert.Empty(rendered.FindAll("[aria-label=Result]"));
    }

    [Fact]
    public async Task SelectingAJobDisablesCardActionsWithoutARegisteredVerbHandler()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (rendered, _) = RenderJobWithCardActions(ui);

        // Act
        await rendered.Find(".job-row").ClickAsync(new());

        // Assert
        Assert.True(rendered.FindAll(".card-actions button")[1].HasAttribute("disabled"));
    }

    [Fact]
    public async Task SubmittingACardActionRunsTheRegisteredVerbHandler()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (rendered, handler) = RenderJobWithCardActions(ui);
        await rendered.Find(".job-row").ClickAsync(new());

        // Act
        await rendered.FindAll(".card-actions button")[0].ClickAsync(new());

        // Assert
        var request = Assert.Single(handler.Requests);
        Assert.Equal((JobCards.Verb, "Archive"), (request.Verb, request.Data["id"]));
        Assert.Equal("Followed up on Archive", rendered.Find(".card-action-status").TextContent);
    }

    [Fact]
    public async Task RenderingTheListWithoutASelectionDoesNotReadJobLogs()
    {
        // Arrange
        await using var ui = new BunitContext();
        var logs = new JobLogReads();

        // Act
        Render(ui, logs.Context);

        // Assert
        Assert.Empty(logs.Reads);
    }

    [Fact]
    public async Task SelectingAJobReadsAndShowsItsLogEntries()
    {
        // Arrange
        await using var ui = new BunitContext();
        var logs = new JobLogReads();
        var rendered = Render(ui, logs.Context);

        // Act
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        // Assert
        Assert.Contains("Started.", rendered.Find("[role=log]").TextContent);
        Assert.All(logs.Reads, id => Assert.Equal(logs.Running.Id, id));
    }

    [Fact]
    public async Task SelectedJobShowsNewLogEntriesEvenWhenItsProgressHasNotChanged()
    {
        // Arrange
        await using var ui = new BunitContext();
        var logs = new JobLogReads();
        var rendered = Render(ui, logs.Context);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());
        logs.Entries.Add(new(logs.Running.UpdatedAt, 1, "Warning", "Microsoft returned HTTP 503."));

        // Act
        rendered.Render(parameters => parameters.Add(tab => tab.Context,
            logs.Context with { WorkItems = [logs.Running, logs.Other] }));

        // Assert
        Assert.Contains("Microsoft returned HTTP 503.", rendered.Find("[role=log]").TextContent);
        Assert.All(logs.Reads, id => Assert.Equal(logs.Running.Id, id));
    }

    [Fact]
    public async Task SelectingAnotherJobReplacesThePreviousLogWithTheNewJobsEmptyState()
    {
        // Arrange
        await using var ui = new BunitContext();
        var logs = new JobLogReads();
        var rendered = Render(ui, logs.Context);
        await rendered.FindAll(".job-row")[0].ClickAsync(new());

        // Act
        await rendered.FindAll(".job-row")[1].ClickAsync(new());

        // Assert
        Assert.Equal(logs.Other.Id, logs.Reads[^1]);
        Assert.Empty(rendered.FindAll("[role=log]"));
        Assert.Contains("No recent log entries.", rendered.Find(".job-log").TextContent);
    }

    [Theory]
    [InlineData(true, "Microsoft returned HTTP 503.")]
    [InlineData(false, "HTTP 503")]
    public async Task ASelectedJobRereadsItsLogOnlyForItsOwnOwnersJobsChanges(bool forOwner, string logText)
    {
        // Arrange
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
        const string message = "Microsoft returned HTTP 503.";
        entries.Add(new(running.UpdatedAt, 1, "Warning", message));
        var changedOwner = forOwner ? owner : Guid.NewGuid();

        // Act
        await rendered.InvokeAsync(() => changes.Publish(changedOwner, ChangeTopic.Jobs));

        // Assert
        Assert.Equal(forOwner, rendered.Find("[role=log]").TextContent.Contains(logText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task JobLogAnnouncesLoadingWhileItsReadIsPending()
    {
        // Arrange
        await using var ui = new BunitContext();
        var item = Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();

        // Act
        var rendered = RenderJobLog(ui, item, (_, ct) => pending.Task.WaitAsync(ct));

        // Assert
        Assert.Equal("Loading job log…", rendered.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task JobLogAnnouncesWhenAPendingReadReturnsNoResult()
    {
        // Arrange
        await using var ui = new BunitContext();
        var item = Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var rendered = RenderJobLog(ui, item, (_, _) => pending.Task);

        // Act
        pending.SetResult(null);

        // Assert
        rendered.WaitForAssertion(() => Assert.Equal("The job log is temporarily unavailable.", rendered.Find("[role=status]").TextContent));
    }

    [Fact]
    public async Task JobLogAnnouncesRecoveryWhenTheNextReadSucceedsWithoutEntries()
    {
        // Arrange
        await using var ui = new BunitContext();
        var item = Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var reads = 0;
        var rendered = RenderJobLog(ui, item, (_, _) => ++reads == 1
            ? pending.Task
            : Task.FromResult<IReadOnlyList<JobLogEntry>?>([]));
        pending.SetResult(null);
        rendered.WaitForState(() => rendered.Find("[role=status]").TextContent == "The job log is temporarily unavailable.");

        // Act
        rendered.Render(parameters => parameters.Add(log => log.Item, item));

        // Assert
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
    public async Task DescriptorKeepsTheLegacyPaneIdAndQueueMetadata()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<TasksPaneView>();
        var manager = ui.Services.GetRequiredService<PaneViewManager>();
        var context = new PaneViewContext([Job("r1", WorkItemStatus.Running)], null, default, default);

        // Act
        var tabs = manager.Compose(context);

        // Assert
        var tab = Assert.Single(tabs);
        Assert.Equal(("workstreams", "Queue", "✓"), (tab.Id, tab.Title, tab.Icon));
        Assert.Equal(PaneGroup.Manage, tab.Group);
    }

    [Fact]
    public async Task TheComposedQueuePageRendersItsJobs()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<TasksPaneView>();
        var page = ui.Services.GetRequiredService<PaneViewManager>()
            .Compose(new PaneViewContext([Job("r1", WorkItemStatus.Running)], null, default, default))
            .Single().ControlPage;

        // Act
        var rendered = ui.Render(page.Content(page.Context));

        // Assert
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

    private static WorkItemProgress JobWithSavedCards() => Job("r1", WorkItemStatus.Completed) with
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

    private static (IRenderedComponent<TasksTab> Rendered, JobCards.RecordingHandler Handler) RenderJobWithCardActions(BunitContext ui)
    {
        var owner = Guid.NewGuid();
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
        return (Render(ui, new PaneViewContext([item], null, default, default, OwnerId: owner)), handler);
    }

    private static IRenderedComponent<JobLog> RenderJobLog(BunitContext ui, WorkItemProgress item,
        Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>> read) =>
        ui.Render<JobLog>(parameters => parameters.Add(log => log.Item, item).Add(log => log.Read, read));

    private static string[] Titles(IRenderedComponent<TasksTab> rendered) =>
        rendered.FindAll(".job-row__title").Select(title => title.TextContent).ToArray();

    private sealed class JobLogReads
    {
        public WorkItemProgress Running { get; } = Job("running", WorkItemStatus.Running);
        public WorkItemProgress Other { get; } = Job("other", WorkItemStatus.Failed);
        public List<JobLogEntry> Entries { get; }
        public List<string> Reads { get; } = [];
        public PaneViewContext Context { get; }

        public JobLogReads()
        {
            Entries = [new(Running.UpdatedAt, 1, "Information", "Started.")];
            Context = new([Running, Other], null, default, default, ReadJobLog: (id, _) =>
            {
                Reads.Add(id);
                return Task.FromResult<IReadOnlyList<JobLogEntry>?>(id == Running.Id ? Entries.ToArray() : []);
            });
        }
    }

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
