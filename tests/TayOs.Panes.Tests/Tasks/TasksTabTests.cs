using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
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
    public void AReadOnlyTaskSourceShowsItsSavedListWithoutAChangeAccessLink()
    {
        // Arrange
        var source = Source("work", "Work", TaskSourceStatus.Fresh, List("work", ("Saved task", null, false, null)))
            with { IsReadOnlySource = true, CanChangeAccess = false };
        using var ui = CreateContext(new Inputs(new([source], [])), out _);

        // Act
        var tab = Render(ui);

        // Assert
        var notice = tab.Find("[data-state=task-write-access]");
        Assert.Equal("Read-only source", notice.TextContent.Trim());
        Assert.Null(notice.QuerySelector("a"));
        Assert.Equal(["Saved task"], Titles(tab));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() == "New task");
    }

    [Fact]
    public void AReadOnlyTaskCanOpenItsOriginalSourceFromTheDetails()
    {
        // Arrange
        var list = List("work", ("Saved task", null, false, "Team repository"));
        var url = new Uri("https://tasks.example.test/issues/7");
        list = list with { Items = [list.Items[0] with { Link = url }] };
        var source = Source("work", "Work", TaskSourceStatus.Fresh, list) with { IsReadOnlySource = true };
        using var ui = CreateContext(new Inputs(new([source], [])), out _);
        var tab = Render(ui);

        // Act
        OpenNotes(tab, "Saved task");

        // Assert
        var link = tab.Find(".task-notes-detail a");
        Assert.Equal("Open in source", link.TextContent);
        Assert.Equal(url.AbsoluteUri, link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Equal("Team repository", tab.Find(".task-notes").TextContent);
    }

    [Fact]
    public void GroupsListsByAccountAndShowsDueDatesOfIncompleteTasks()
    {
        // Arrange
        using var ui = CreateContext(AccountListsInputs(), out _);

        // Act
        var tab = Render(ui);

        // Assert
        var groups = tab.FindAll(".task-account");
        Assert.Equal(["Personal", "Work"], groups.Select(group => group.GetAttribute("aria-label")));
        Assert.All(groups, group => Assert.Equal("Inbox", Assert.Single(group.RailItems()).RailText()));
        Assert.Equal(["2", "1"], groups.Select(group => group.RailItems()[0].RailCount()));
        Assert.Equal("page", groups[0].QuerySelector("li button")!.GetAttribute("aria-current"));
        Assert.Equal(["Past due", "Due today"], Titles(tab));
        var rows = tab.FindAll(".task-items__row");
        Assert.Equal("Overdue · Dec 22", rows[0].QuerySelector(".task-items__status")!.TextContent.Trim());
        var describedBy = rows[0].QuerySelector("button")!.GetAttribute("aria-describedby");
        Assert.Equal("Overdue · Dec 22", tab.Find($"#{describedBy}").TextContent.Trim());
        Assert.Equal("Due today", rows[1].QuerySelector(".task-items__status")!.TextContent.Trim());
        Assert.DoesNotContain("Incomplete", tab.Find(".task-items").TextContent);
        Assert.Single(tab.FindAll(".task-items__row:first-child button"));
        Assert.Equal("Personal / Inbox", tab.Find("#task-items-title").TextContent.Trim());
        Assert.Equal("Incomplete", tab.Shell().RailSummary);
    }

    [Fact]
    public void ViewingATasksNotesShowsThemAsPlainTextWithItsListAndDueDate()
    {
        // Arrange
        using var ui = CreateContext(AccountListsInputs(), out _);
        var tab = Render(ui);

        // Act
        OpenNotes(tab, "Past due");

        // Assert
        Assert.Contains("task-items__row--selected", tab.FindAll(".task-items__row")[0].ClassName);
        Assert.Equal("<b>Not markup</b>\nSecond line", tab.Find(".task-notes").TextContent);
        Assert.Empty(tab.FindAll(".task-notes b"));
        Assert.Contains("Personal / Inbox", tab.Find(".task-notes-detail").TextContent);
        Assert.Empty(tab.FindAll(".task-notes-detail [role=toolbar]"));
        Assert.Contains($"Overdue · Due {new DateOnly(2026, 12, 22):d}", tab.Find(".task-notes-detail").TextContent);
        Assert.DoesNotContain("Incomplete", tab.Find(".task-notes-detail").TextContent);
    }

    [Fact]
    public void ShowingCompletedTasksListsThemAfterTheIncompleteOnes()
    {
        // Arrange
        using var ui = CreateContext(AccountListsInputs(), out _);
        var tab = Render(ui);
        OpenNotes(tab, "Past due");

        // Act
        Button(tab, "Show completed").Click();

        // Assert
        Assert.Equal(["Past due", "Due today", "Finished"], Titles(tab));
        Assert.Equal("Completed", tab.FindAll(".task-items__status")[2].TextContent.Trim());
        Assert.Equal([false, false, true], tab.FindAll(".task-items__row").Select(row => row.ClassList.Contains("task-items__row--completed")));
    }

    [Fact]
    public void ChoosingAnotherAccountsListShowsItsTasksAndClosesTheNotes()
    {
        // Arrange
        using var ui = CreateContext(AccountListsInputs(), out _);
        var tab = Render(ui);
        OpenNotes(tab, "Past due");
        Button(tab, "Show completed").Click();

        // Act
        tab.Find("[aria-label=Work] li button").Click();

        // Assert
        Assert.Equal(["Work task"], Titles(tab));
        Assert.Empty(tab.FindAll(".task-notes"));
    }

    [Fact]
    public void DistinguishesAnEmptyListFromFailedAndReconnectSources()
    {
        // Arrange
        using var ui = CreateContext(SourceStatesInputs(), out _);

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Contains("This list has no tasks.", tab.Find("[data-state=tasks-empty]").TextContent);
        Assert.Contains("Last refreshed just now.", tab.Find("[aria-label='Empty account'] [role=status]").TextContent);
        Assert.Equal("0", Assert.Single(tab.Find("[aria-label='Empty account']").RailItems()).RailCount());
        Assert.Contains("Tasks are unavailable.", tab.Find("[aria-label='Failed account'] [role=status]").TextContent);
        Assert.Contains("Reconnect this account", tab.Find("[aria-label='Reconnect account'] [role=status]").TextContent);
        Assert.Equal("./connections/accounts", tab.Find("[aria-label='Reconnect account'] a").GetAttribute("href"));
        Assert.Equal("./connections/accounts/add?intent=tasks&returnTo=tasks", tab.Find("[data-state=task-access-missing] a").GetAttribute("href"));
    }

    [Fact]
    public void ChoosingAStaleListReportsItsFailedRefreshInsteadOfAnEmptyList()
    {
        // Arrange
        using var ui = CreateContext(SourceStatesInputs(), out _);
        var tab = Render(ui);

        // Act
        tab.Find("[aria-label='Stale account'] li button").Click();

        // Assert
        Assert.Contains("Refresh failed", tab.Find("[data-state=task-list-status]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=tasks-empty]"));
    }

    [Fact]
    public async Task RefreshQueuesOnlyTheSelectedAccount()
    {
        // Arrange
        var source = Source("work", "Work", TaskSourceStatus.Fresh, List("work"));
        var personal = Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal"));
        using var ui = CreateContext(new Inputs(new([source, personal], [])), out _);
        var tab = Render(ui);

        // Act
        await tab.Find("button[aria-label='Refresh tasks for Work']").ClickAsync(new());

        // Assert
        var call = Assert.Single(_jobs.ReceivedCalls());
        var request = Assert.IsType<TabWorkRequest>(call.GetArguments()[0]);
        Assert.Equal(TaskJobKinds.Refresh, request.Kind);
        Assert.Equal("work", request.ConnectionAlias);
    }

    [Fact]
    public void ARunningRefreshShowsProgressAndDisablesItsRefreshButton()
    {
        // Arrange
        var source = Source("work", "Work", TaskSourceStatus.Fresh, List("work"));
        using var ui = CreateContext(new Inputs(new([source], [])), out _);
        var tab = Render(ui);
        var refresh = new WorkItemProgress("refresh", "Tasks", "Refresh tasks", WorkItemStatus.Running, 0, "",
            Now, [], [], TaskJobKinds.Refresh, "work");

        // Act
        SetProgress(tab, refresh);

        // Assert
        Assert.Contains("Refreshing tasks", tab.Find("[aria-label=Work] [role=status]").TextContent);
        Assert.True(tab.Find("button[aria-label='Refresh tasks for Work']").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 2)]
    public async Task OnlyTaskSourceChangesForTheCurrentOwnerReloadTheLists(bool tasksTopic, bool currentOwner, int expectedReads)
    {
        // Arrange
        var source = Source("work", "Work", TaskSourceStatus.Fresh, List("work"));
        var inputs = new Inputs(new([source], []));
        using var ui = CreateContext(inputs, out var changes);
        var tab = Render(ui);
        inputs.Data = new([source with { Status = TaskSourceStatus.Reconnect, Lists = [] }], []);
        var topic = tasksTopic ? TaskChangeTopics.Sources("work") : ChangeTopic.Jobs;
        var owner = currentOwner ? _owner : Guid.NewGuid();

        // Act
        await tab.InvokeAsync(() => changes.Publish(owner, topic));

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Equal(expectedReads, inputs.Reads);
            Assert.Equal(expectedReads == 1 ? 1 : 0, tab.FindAll("[data-state=tasks-empty]").Count);
        });
    }

    [Fact]
    public async Task ANewTaskDraftKeepsItsTitleAcrossSourceReloads()
    {
        // Arrange
        var source = Writable(List("work"));
        var inputs = new Inputs(new([source], []));
        using var ui = CreateContext(inputs, out var changes);
        var tab = Render(ui);
        FillNewTaskDraft(tab);

        // Act
        await tab.InvokeAsync(() => changes.Publish(_owner, TaskChangeTopics.Sources("work")));

        // Assert
        tab.WaitForState(() => inputs.Reads == 2);
        Assert.Equal("Send synthetic quote", tab.Find("#task-editor-name").GetAttribute("value"));
    }

    [Fact]
    public async Task SubmittingANewTaskQueuesTheDraftInItsSelectedListAfterReload()
    {
        // Arrange
        var source = Writable(List("work"));
        var inputs = new Inputs(new([source], []));
        using var ui = CreateContext(inputs, out var changes);
        var queued = CaptureWrites();
        var tab = Render(ui);
        FillNewTaskDraft(tab);
        await tab.InvokeAsync(() => changes.Publish(_owner, TaskChangeTopics.Sources("work")));
        tab.WaitForState(() => inputs.Reads == 2);

        // Act
        await tab.Find(".task-editor").SubmitAsync(new());

        // Assert
        var request = Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
        Assert.Equal(source.Source, request.Source);
        Assert.Equal(source.Lists[0].List.Key, request.List);
        Assert.Equal(TaskWriteAction.Create, request.Action);
        Assert.Equal("Send synthetic quote", request.Draft!.Title);
        Assert.Equal("Ask about terms.", request.Draft.Notes);
        Assert.Equal(new DateOnly(2026, 12, 31), request.Draft.Due!.Value.InTimeZone(TimeZoneInfo.Utc));
        Assert.Contains("Queued", tab.Find("[data-state=task-write-progress]").TextContent);
    }

    [Fact]
    public async Task AnUnconfirmedCreateKeepsItsDraftVisibleButDisablesSave()
    {
        // Arrange
        using var ui = CreateContext(new Inputs(new([Writable(List("work"))], [])), out _);
        CaptureWrites();
        var tab = Render(ui);
        FillNewTaskDraft(tab);
        await tab.Find(".task-editor").SubmitAsync(new());

        // Act
        SetProgress(tab, UnconfirmedCreate());

        // Assert
        Assert.Contains("did not confirm", tab.Find("[data-state=task-write-progress]").TextContent);
        Assert.True(Button(tab, "Save task").HasAttribute("disabled"));
        Assert.Equal("Send synthetic quote", tab.Find("#task-editor-name").GetAttribute("value"));
    }

    [Fact]
    public async Task SubmittingAnUnconfirmedCreateAgainDoesNotQueueAnotherWrite()
    {
        // Arrange
        using var ui = CreateContext(new Inputs(new([Writable(List("work"))], [])), out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        FillNewTaskDraft(tab);
        await tab.Find(".task-editor").SubmitAsync(new());
        SetProgress(tab, UnconfirmedCreate());

        // Act
        await tab.Find(".task-editor").SubmitAsync(new());

        // Assert
        Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
    }

    [Fact]
    public async Task SubmittingAnEditUsesTheOriginalVersionAndPreservesItsTimedDueDate()
    {
        // Arrange
        var list = List("work", ("Initial title", new TimedDue(Now), false, "Initial notes"));
        using var ui = CreateContext(new Inputs(new([Writable(list)], [])), out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        EditFromNotes(tab, "Initial title");
        tab.Find("#task-editor-name").Input("My edit");

        // Act
        await tab.Find(".task-editor").SubmitAsync(new());

        // Assert
        var request = Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
        Assert.Equal("v1", request.Version);
        Assert.True(request.Draft!.Due is { } due && due is TimedDue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditConflictDisablesSaveAndShowsWhatCanBeReviewed(bool hasCurrentVersion)
    {
        // Arrange
        var (inputs, latest, _) = EditConflictInputs();
        using var ui = CreateContext(inputs, out _);
        CaptureWrites();
        var tab = Render(ui);
        await QueueOriginalEditAsync(tab);
        if (hasCurrentVersion)
            inputs.Data = latest;

        // Act
        SetProgress(tab, WriteConflict());

        // Assert
        Assert.True(Button(tab, "Save task").HasAttribute("disabled"));
        if (hasCurrentVersion)
        {
            Assert.Contains("Current task: Provider title", tab.Find(".task-notes-detail").TextContent);
            Assert.Contains("Provider notes", tab.Find(".task-notes-detail").TextContent);
        }
        else
        {
            Assert.Contains("Refresh the account to check the current task.", tab.Markup);
        }
    }

    [Fact]
    public async Task UsingTheCurrentVersionKeepsTheEditedTitleInTheDraft()
    {
        // Arrange
        var (inputs, latest, _) = EditConflictInputs();
        using var ui = CreateContext(inputs, out _);
        CaptureWrites();
        var tab = Render(ui);
        await QueueOriginalEditAsync(tab);
        inputs.Data = latest;
        SetProgress(tab, WriteConflict());

        // Act
        Button(tab, "Use current version").Click();

        // Assert
        Assert.Equal("My edit", tab.Find("#task-editor-name").GetAttribute("value"));
    }

    [Fact]
    public async Task SubmittingARebasedEditUsesCurrentValuesForUnchangedFields()
    {
        // Arrange
        var (inputs, latest, updated) = EditConflictInputs();
        using var ui = CreateContext(inputs, out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        await QueueOriginalEditAsync(tab);
        inputs.Data = latest;
        SetProgress(tab, WriteConflict());
        Button(tab, "Use current version").Click();

        // Act
        await tab.Find(".task-editor").SubmitAsync(new());

        // Assert
        Assert.Equal(2, queued.Count);
        var request = Assert.IsType<TaskWriteRequest>(queued[1]);
        Assert.Equal("v2", request.Version);
        Assert.Equal(updated.Key.TaskId, request.TaskId);
        Assert.Equal("My edit", request.Draft!.Title);
        Assert.Equal("Provider notes", request.Draft.Notes);
        Assert.Equal(updated.Fields.Due, request.Draft.Due);
    }

    [Fact]
    public async Task CompletingARebasedEditClosesTheEditor()
    {
        // Arrange
        var (inputs, latest, _) = EditConflictInputs();
        using var ui = CreateContext(inputs, out _);
        CaptureWrites();
        var tab = Render(ui);
        await QueueOriginalEditAsync(tab);
        inputs.Data = latest;
        SetProgress(tab, WriteConflict());
        Button(tab, "Use current version").Click();
        await tab.Find(".task-editor").SubmitAsync(new());

        // Act
        SetProgress(tab, Progress("write-2", WorkItemStatus.Completed, "Task saved."));

        // Assert
        Assert.Empty(tab.FindAll(".task-editor"));
    }

    [Fact]
    public void ASourceWithoutWriteAccessShowsTheChangeAccessLinkInsteadOfWriteActions()
    {
        // Arrange
        var source = Writable(List("work", ("Call back", null, false, null))) with { HasWriteGrant = false };
        using var ui = CreateContext(new Inputs(new([source], [])), out _);
        var tab = Render(ui);

        // Act
        OpenNotes(tab, "Call back");

        // Assert
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() is "New task" or "Edit" or "Complete" or "Reopen");
        Assert.Equal("./connections/accounts/work?accounts=change&account=work&addAccess=tasks.write", tab.Find("[data-state=task-write-access] a").GetAttribute("href"));
        Assert.DoesNotContain("Work", tab.Find("[data-state=task-write-access]").TextContent);
    }

    [Fact]
    public async Task ReloadingAfterWriteAccessIsGrantedShowsTheNewTaskAction()
    {
        // Arrange
        var source = Writable(List("work"));
        var inputs = new Inputs(new([source with { HasWriteGrant = false }], []));
        using var ui = CreateContext(inputs, out var changes);
        var tab = Render(ui);
        inputs.Data = new([source], []);

        // Act
        await tab.InvokeAsync(() => changes.Publish(_owner, TaskChangeTopics.Sources("work")));

        // Assert
        tab.WaitForAssertion(() => Assert.NotNull(Button(tab, "New task")));
    }

    [Fact]
    public void ATaskWithoutAVersionHasNoCompleteActionEvenWithWriteAccess()
    {
        // Arrange
        var list = List("work", ("No version", null, false, null));
        list = list with { Items = [list.Items[0] with { Version = "" }] };
        using var ui = CreateContext(new Inputs(new([Writable(list)], [])), out _);
        var tab = Render(ui);

        // Act
        OpenNotes(tab, "No version");

        // Assert
        Assert.Contains("No version", tab.Find(".task-notes-detail").TextContent);
        Assert.Empty(tab.FindAll("button[aria-label='Complete No version']"));
    }

    [Theory]
    [InlineData(false, TaskWriteAction.Complete, "v1")]
    [InlineData(true, TaskWriteAction.Reopen, "v2")]
    public async Task AVersionedTaskCanBeCompletedOrReopenedFromItsDetails(bool completed, TaskWriteAction action, string version)
    {
        // Arrange
        var list = List("work", ("Call back", null, completed, null));
        var item = list.Items[0] with { Version = version };
        list = list with { Items = [item] };
        using var ui = CreateContext(new Inputs(new([Writable(list)], [])), out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        if (completed)
            Button(tab, "Show completed").Click();
        OpenNotes(tab, "Call back");

        // Act
        await tab.Find($".task-notes-detail button[aria-label='{action} Call back']").ClickAsync(new());

        // Assert
        var request = Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
        Assert.Equal(action, request.Action);
        Assert.Equal(version, request.Version);
        Assert.Equal(item.Key.TaskId, request.TaskId);
    }

    [Fact]
    public async Task ACompletedWriteRemovesTheTaskFromTheIncompleteList()
    {
        // Arrange
        var list = List("work", ("Call back", null, false, null), ("Other task", null, false, null));
        var source = Writable(list);
        var inputs = new Inputs(new([source], []));
        using var ui = CreateContext(inputs, out _);
        CaptureWrites();
        var tab = Render(ui);
        OpenNotes(tab, "Call back");
        await tab.Find(".task-notes-detail button[aria-label='Complete Call back']").ClickAsync(new());
        var completed = list.Items[0] with { IsCompleted = true, Version = "v2" };
        inputs.Data = new([source with { Lists = [list with { Items = [completed, list.Items[1]] }] }], []);

        // Act
        SetProgress(tab, Progress("write-1", WorkItemStatus.Completed, "Task completed."));

        // Assert
        Assert.Equal(["Other task"], Titles(tab));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartingADifferentDraftAfterAnEditConflictEnablesSave(bool create)
    {
        // Arrange
        var list = List("work", ("First task", null, false, null), ("Other task", null, false, null));
        using var ui = CreateContext(new Inputs(new([Writable(list)], [])), out _);
        CaptureWrites();
        var tab = Render(ui);
        await QueueFirstTaskEditConflictAsync(tab);
        if (!create)
            OpenNotes(tab, "Other task");
        var startDraft = create
            ? Button(tab, "New task")
            : tab.Find(".task-notes-detail button[aria-label='Edit Other task']");

        // Act
        startDraft.Click();

        // Assert
        Assert.False(Button(tab, "Save task").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherTaskOrNewDraftCanBeSavedAfterAnEditConflict(bool create)
    {
        // Arrange
        var list = List("work", ("First task", null, false, null), ("Other task", null, false, null));
        using var ui = CreateContext(new Inputs(new([Writable(list)], [])), out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        await QueueFirstTaskEditConflictAsync(tab);
        if (create)
            Button(tab, "New task").Click();
        else
            EditFromNotes(tab, "Other task");
        tab.Find("#task-editor-name").Input("My other draft");

        // Act
        await tab.Find(".task-editor").SubmitAsync(new());

        // Assert
        Assert.Equal(2, queued.Count);
        var request = Assert.IsType<TaskWriteRequest>(queued[1]);
        Assert.Equal(create ? TaskWriteAction.Create : TaskWriteAction.Edit, request.Action);
        Assert.Equal(create ? null : list.Items[1].Key.TaskId, request.TaskId);
    }

    [Fact]
    public async Task AnAlreadyCompletedConflictShowsTheCurrentStatusWithoutAReopenAction()
    {
        // Arrange
        var (inputs, latest) = CompletionConflictInputs();
        using var ui = CreateContext(inputs, out _);
        CaptureWrites();
        var tab = Render(ui);
        await QueueCompletionWithOtherDraftAsync(tab);
        inputs.Data = latest;

        // Act
        SetProgress(tab, WriteConflict());

        // Assert
        Assert.Contains("Completed", tab.Find(".task-notes-detail").TextContent);
        Assert.Empty(tab.FindAll("button[aria-label='Reopen First task']"));
    }

    [Fact]
    public async Task DismissingAnAlreadyCompletedConflictRestoresActionsWithoutQueuingAnotherWrite()
    {
        // Arrange
        var (inputs, latest) = CompletionConflictInputs();
        using var ui = CreateContext(inputs, out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        await QueueCompletionWithOtherDraftAsync(tab);
        inputs.Data = latest;
        SetProgress(tab, WriteConflict());

        // Act
        Button(tab, "Dismiss conflict").Click();

        // Assert
        Assert.NotNull(tab.Find(".task-notes-detail button[aria-label='Reopen First task']"));
        Assert.NotNull(tab.Find(".task-notes-detail button[aria-label='Edit First task']"));
        Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
    }

    [Fact]
    public async Task ReopeningAnotherDraftAfterDismissingAConflictPreservesItsEdits()
    {
        // Arrange
        var (inputs, latest) = CompletionConflictInputs();
        using var ui = CreateContext(inputs, out _);
        var queued = CaptureWrites();
        var tab = Render(ui);
        await QueueCompletionWithOtherDraftAsync(tab);
        inputs.Data = latest;
        SetProgress(tab, WriteConflict());
        Button(tab, "Dismiss conflict").Click();

        // Act
        OpenNotes(tab, "Other task");

        // Assert
        Assert.Equal("Keep this draft", tab.Find("#task-editor-name").GetAttribute("value"));
        Assert.IsType<TaskWriteRequest>(Assert.Single(queued));
    }

    private TaskSourceSnapshot Writable(TaskListSnapshot list) =>
        Source("work", "Work", TaskSourceStatus.Fresh, list) with { HasWriteGrant = true };

    private List<object?> CaptureWrites()
    {
        var writes = new List<object?>();
        _jobs.QueueAsync(Arg.Is<TabWorkRequest>(request => request.Kind == TaskJobKinds.Write), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                writes.Add(call.Arg<TabWorkRequest>().Input);
                return Progress($"write-{writes.Count}", WorkItemStatus.Queued, "Queued.");
            });
        return writes;
    }

    private static void FillNewTaskDraft(IRenderedComponent<TasksTab> tab)
    {
        Button(tab, "New task").Click();
        tab.Find("#task-editor-name").Input("Send synthetic quote");
        tab.Find("#task-editor-notes").Input("Ask about terms.");
        tab.Find("#task-editor-due").Change("2026-12-31");
    }

    private (Inputs Inputs, TasksPaneData Latest, TaskItem Updated) EditConflictInputs()
    {
        var list = List("work", ("Initial title", new TimedDue(Now), false, "Initial notes"));
        var source = Writable(list);
        var updated = list.Items[0] with
        {
            Version = "v2", Fields = new("Provider title", "Provider notes", new TaskDue(new DateDue(new(2026, 12, 25))))
        };
        return (new(new([source], [])), new([source with { Lists = [list with { Items = [updated] }] }], []), updated);
    }

    private static async Task QueueOriginalEditAsync(IRenderedComponent<TasksTab> tab)
    {
        EditFromNotes(tab, "Initial title");
        tab.Find("#task-editor-name").Input("My edit");
        await tab.Find(".task-editor").SubmitAsync(new());
    }

    private async Task QueueFirstTaskEditConflictAsync(IRenderedComponent<TasksTab> tab)
    {
        EditFromNotes(tab, "First task");
        tab.Find("#task-editor-name").Input("My first edit");
        await tab.Find(".task-editor").SubmitAsync(new());
        SetProgress(tab, WriteConflict());
    }

    private (Inputs Inputs, TasksPaneData Latest) CompletionConflictInputs()
    {
        var list = List("work", ("First task", null, false, null), ("Other task", null, false, null));
        var source = Writable(list);
        var current = list.Items[0] with { IsCompleted = true, Version = "v2" };
        return (new(new([source], [])), new([source with { Lists = [list with { Items = [current, list.Items[1]] }] }], []));
    }

    private static async Task QueueCompletionWithOtherDraftAsync(IRenderedComponent<TasksTab> tab)
    {
        EditFromNotes(tab, "Other task");
        tab.Find("#task-editor-name").Input("Keep this draft");
        OpenNotes(tab, "First task");
        await tab.Find(".task-notes-detail button[aria-label='Complete First task']").ClickAsync(new());
    }

    private static WorkItemProgress UnconfirmedCreate() =>
        Progress("write-1", WorkItemStatus.Failed, "The provider did not confirm this change.", TaskJobKinds.WriteUnconfirmed);

    private static WorkItemProgress WriteConflict() =>
        Progress("write-1", WorkItemStatus.Failed, "Review the current task.", TaskJobKinds.WriteConflict);

    private static WorkItemProgress Progress(string id, WorkItemStatus status, string message, string? error = null) =>
        new(id, "Tasks", "Task change", status, 0, message, Now, [], [], TaskJobKinds.Write, "work") { ErrorCode = error };

    private void SetProgress(IRenderedComponent<TasksTab> tab, WorkItemProgress job) =>
        tab.Render(parameters => parameters.Add(component => component.Context, View([job])));

    [Fact]
    public void ATodayDestinationSelectsItsListAndTask()
    {
        // Arrange
        using var ui = CreateContext(TodayDestinationInputs(), out _);

        // Act
        var tab = RenderTodayDestination(ui);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Quarterly numbers", tab.Find(".task-notes").TextContent));
        Assert.Equal(["Send report"], tab.FindAll(".task-items__title").Select(element => element.TextContent));
    }

    [Fact]
    public void ReapplyingTheSameTodayDestinationKeepsTheManuallySelectedList()
    {
        // Arrange
        using var ui = CreateContext(TodayDestinationInputs(), out _);
        var tab = RenderTodayDestination(ui);
        tab.WaitForState(() => tab.FindAll(".task-notes").Count > 0);
        tab.Find("[aria-label=Personal] li button").Click();

        // Act
        tab.Render(parameters => parameters
            .Add(value => value.Value, ReportDestination())
            .AddChildContent<TasksTab>(child => child.Add(component => component.Context, View())));

        // Assert
        Assert.Equal(["Personal task"], tab.FindAll(".task-items__title").Select(element => element.TextContent));
    }

    private Inputs TodayDestinationInputs() => new(new([
        Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal", ("Personal task", null, false, null))),
        Source("work", "Work", TaskSourceStatus.Fresh, List("work", ("Send report", null, false, "Quarterly numbers")))
    ], []));

    private IRenderedComponent<CascadingValue<PaneNavigation>> RenderTodayDestination(BunitContext ui) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(value => value.Value, ReportDestination())
            .AddChildContent<TasksTab>(child => child.Add(component => component.Context, View())));

    private static PaneNavigation ReportDestination() =>
        new(new(TasksPaneView.PaneId, "inbox", "work", "Send report"), default);

    private Inputs AccountListsInputs() => new(new([
        Source("personal", "Personal", TaskSourceStatus.Fresh, List("personal",
            ("Finished", new DateDue(new(2026, 12, 1)), true, null),
            ("Due today", new TimedDue(Now), false, null),
            ("Past due", new DateDue(new(2026, 12, 22)), false, "<b>Not markup</b>\nSecond line"))),
        Source("work", "Work", TaskSourceStatus.Fresh, List("work", ("Work task", null, false, null)))
    ], []));

    private Inputs SourceStatesInputs() => new(new([
        Source("empty", "Empty account", TaskSourceStatus.Fresh, List("empty")),
        Source("stale", "Stale account", TaskSourceStatus.Stale, List("stale")),
        Source("failed", "Failed account", TaskSourceStatus.Unavailable),
        Source("reconnect", "Reconnect account", TaskSourceStatus.Reconnect)
    ], [new("missing", "Mail only", TasksAccountAccess.Read)]));

    private BunitContext CreateContext(Inputs inputs, out FakeOwnerChanges changes)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(_owner);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.AddCurrentUser();
        ui.Services.AddSingleton<ITasksPaneInputs>(inputs);
        ui.Services.AddSingleton<IErrorBoundaryLogger, FailOnControlError>();
        ui.Services.AddSingleton(_jobs);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.Services.AddSingleton(new AccountPaneProviders(new Dictionary<string, AccountProvider>()));
        ui.Services.AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddSettingsSection<AccountsSection>();
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/tasks.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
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
        tab.FindAll(".task-items__title").Select(element => element.TextContent).ToArray();

    private static void OpenNotes(IRenderedComponent<TasksTab> tab, string title) =>
        tab.Find($".task-items button[aria-label='View notes for {title}']").Click();

    private static void EditFromNotes(IRenderedComponent<TasksTab> tab, string title)
    {
        OpenNotes(tab, title);
        tab.Find($".task-notes-detail button[aria-label='Edit {title}']").Click();
    }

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

    private sealed class FailOnControlError : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }
}
