using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Accounts;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

public sealed class TasksTab : ControlPane
{
    private ITasksPaneInputs Inputs => RequireUserFeature<ITasksPaneInputs>();
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<TasksTab> Logger { get; set; } = default!;

    private readonly HashSet<string> _queuing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _queueFailures = new(StringComparer.Ordinal);
    private TasksPaneData? _data;
    private TaskSourceKey? _selectedSource;
    private TaskListKey? _selectedList;
    private TaskKey? _selectedTask;
    private PaneDestination? _destination;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private bool _showCompleted;
    private bool _loadFailed;
    private int _loadVersion;
    private Editor? _editor;
    private WriteProgress? _write;
    private bool _submitting;
    private string? _writeError;

    private sealed record Editor(TaskSourceKey Source, TaskListKey List, TaskItem? Original, TaskDraft Draft,
        bool Unconfirmed = false);
    private sealed record WriteProgress(TaskWriteRequest Request, WorkItemProgress Progress);

    // The list heading names the account and list, so the summary only describes the filter.
    protected override string RailSummary => _showCompleted ? "All tasks" : "Incomplete";
    protected override string DetailBackLabel => "Back to tasks";

    protected override async Task OnInitializedAsync()
    {
        Watch([TaskChangeTopics.Sources(), IUserProviders.Changed], LoadAsync);
        await LoadAsync();
    }

    protected override void OnParametersSet() => ApplyDestination();

    protected override Task OnParametersSetAsync() => _write is { Progress.IsTerminal: false } active &&
        Context.WorkItems.FirstOrDefault(item => item.Id == active.Progress.Id) is { } progress
        ? ObserveWriteAsync(active.Request, progress) : Task.CompletedTask;

    // Only a new destination selects its list and task, so reloads don't undo the owner's own selection.
    private void ApplyDestination()
    {
        if (_data is null || Navigation?.Current is not { } destination || destination == _destination) return;
        _destination = destination;
        if (TasksDue.Parse(destination) is not { } parsed) return;
        var (list, task) = parsed;
        _ = SelectListAsync(list);
        if (task is { } key && _selectedList == list)
            _ = SelectTaskAsync(key);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, "./_content/TayOs.Panes/tasks.js");
            var id = await module.InvokeAsync<string>("getTimeZone", Lifetime);
            if (!Lifetime.IsCancellationRequested && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            {
                _zone = zone;
                StateHasChanged();
            }
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (JSException ex) when (!Lifetime.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Cannot read the device time zone; showing Tasks in UTC.");
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("tasks-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Saved Tasks data is temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }

        if (_data is not { } data)
        {
            yield return new PaneStateControl("tasks-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading task lists…");
            yield break;
        }

        foreach (var gap in data.MissingAccess)
            yield return new PaneStateControl($"task-access-{gap.Alias}", PaneRegion.Top, PaneStateKind.Notice,
                $"{gap.DisplayName} doesn't have Tasks access.", AccountSetupLinks.Action(TasksPaneView.PaneId));

        if (_writeError is { } error)
            yield return new PaneStateControl("task-write-error", PaneRegion.CommandInfo, PaneStateKind.Error, error);
        if (_write is { } write && write.Request.Source.OwnerId == Context.OwnerId &&
            (!write.Progress.IsTerminal || write.Request.List == _selectedList || write.Progress.Status == WorkItemStatus.Reconnect))
            yield return new PaneStateControl("task-write-progress", PaneRegion.CommandInfo,
                write.Progress.Status is WorkItemStatus.Completed ? PaneStateKind.Notice
                    : write.Progress.IsTerminal ? PaneStateKind.Error : PaneStateKind.Loading,
                write.Progress.IsTerminal ? write.Progress.Message : $"{write.Progress.Title}: {write.Progress.StatusLabel}.");

        if (data.Sources.Count == 0)
        {
            if (data.MissingAccess.Count == 0)
                yield return new PaneStateControl("tasks-no-sources", PaneRegion.Main, PaneStateKind.Empty,
                    "No accounts with Tasks access are connected.", AccountSetupLinks.Action(TasksPaneView.PaneId));
            yield break;
        }

        var groups = data.Sources.Select(DescribeAccount).ToArray();
        yield return PaneControl.For<TaskListSelector, TaskListSelectorData>("task-lists", PaneRegion.Rail,
            new(groups, _selectedList, Handle<TaskListKey>(SelectListAsync)));

        if (Selection() is not { } selected)
        {
            if (data.Sources.All(source => CurrentStatus(source) == TaskSourceStatus.Fresh && !IsRefreshing(source)))
                yield return new PaneStateControl("tasks-no-lists", PaneRegion.Main, PaneStateKind.Empty, "No task lists found.");
            else
                yield return new PaneStateControl("tasks-awaiting-lists", PaneRegion.Main, PaneStateKind.Notice,
                    "No task lists are available to browse yet. Check each account's status beside its task lists.");
            yield break;
        }

        var (source, list) = selected;
        var listKey = list.List.Key;
        var group = groups.First(group => group.Alias == source.Source.AccountAlias);
        if ((CurrentStatus(source) != TaskSourceStatus.Fresh || IsRefreshing(source)) && !IsWriting(source.Source))
            yield return new PaneStateControl("task-list-status", PaneRegion.Top, PaneStateKind.Notice,
                $"{group.Status} {group.Freshness}".TrimEnd());
        if (source.IsReadOnlySource)
            yield return new PaneStateControl("task-write-access", PaneRegion.Top, PaneStateKind.Notice, "Read-only source");
        else if (!source.HasWriteGrant)
            yield return new PaneStateControl("task-write-access", PaneRegion.Top, PaneStateKind.Notice,
                "This account has read-only Tasks access.",
                source.CanChangeAccess ? ChangeAccessLink(source.Source.AccountAlias) : null);

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), _zone).DateTime);
        var items = list.Items.Where(item => _showCompleted || !item.IsCompleted)
            .Select(item => (Item: item, Due: item.Fields.Due?.InTimeZone(_zone)))
            .OrderBy(row => row.Item.IsCompleted).ThenBy(row => row.Due ?? DateOnly.MaxValue)
            .ThenBy(row => row.Item.Fields.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var sourceLabel = $"{source.DisplayName} / {list.List.Name}";
        var toggleCompleted = new PaneButton(_showCompleted ? "Hide completed" : "Show completed", Handle(ToggleCompletedAsync));
        yield return PaneControl.For<TaskItemList, TaskItemListData>("tasks", PaneRegion.Main, new(sourceLabel,
            items.Select(row => new TaskItemRow(row.Item.Key, row.Item.Fields.Title, RowStatus(row.Item, row.Due, today), row.Item.IsCompleted)).ToArray(),
            _selectedTask,
            CanWrite(source) && !_submitting
                ? [new("New task", Bind((source.Source, listKey), NewTaskAsync)) { Kind = PaneActionKind.Primary }, toggleCompleted]
                : [toggleCompleted],
            Handle<TaskKey>(SelectTaskAsync)));

        if (items.Length == 0 && CurrentStatus(source) == TaskSourceStatus.Fresh && !IsRefreshing(source))
            yield return new PaneStateControl("tasks-empty", PaneRegion.Main, PaneStateKind.Empty,
                list.Items.Count == 0 ? "This list has no tasks." : "This list has no incomplete tasks.");

        var conflict = ConflictFor(source.Source, _selectedTask);
        if (conflict is not null)
        {
            var latest = list.Items.FirstOrDefault(item => item.Key == _selectedTask && item.Version != conflict.Version);
            if (latest is not null)
            {
                var retry = conflict.Action switch
                {
                    TaskWriteAction.Edit when _editor is { } draft && draft.Source == source.Source && draft.Original?.Key == latest.Key =>
                        new PaneButton("Use current version", Bind(latest, RebaseDraftAsync)),
                    TaskWriteAction.Complete when !latest.IsCompleted => CompletionButton(source, latest, "Complete current version"),
                    TaskWriteAction.Reopen when latest.IsCompleted => CompletionButton(source, latest, "Reopen current version"),
                    _ => null
                };
                yield return PaneControl.For<TaskNotes, TaskNotesData>("task-conflict", PaneRegion.Detail,
                    new($"Current task: {latest.Fields.Title}", sourceLabel, latest.Fields.Notes,
                        DetailStatus(latest, today), CanWrite(source) && !_submitting ? retry : null) { Link = latest.Link });
            }
            else
                yield return new PaneStateControl("task-conflict-refresh", PaneRegion.Detail, PaneStateKind.Notice,
                    conflict.Action == TaskWriteAction.Edit
                        ? "Refresh the account to check the current task. Your draft is kept."
                        : "Refresh the account to check the current task.");
            yield return new PaneButtonControl("task-dismiss-conflict", PaneRegion.Detail,
                new("Dismiss conflict", Bind(conflict, DismissConflictAsync)));
        }

        if (_editor is { } editor && editor.Source == source.Source && editor.List == listKey &&
            (editor.Original is null ? _selectedTask is null : editor.Original.Key == _selectedTask))
        {
            yield return PaneControl.For<TaskEditor, TaskEditorData>("task-editor", PaneRegion.Detail,
                new(editor.Original is null ? "New task" : "Edit task", sourceLabel, editor.Draft, _zone,
                    _submitting || IsWriting(source.Source),
                    !CanWrite(source) || _submitting || editor.Unconfirmed ||
                        ConflictFor(editor.Source, editor.Original?.Key) is not null,
                    editor.Unconfirmed, Handle<TaskDraft>(UpdateDraftAsync), Handle(SaveDraftAsync), Handle(CloseEditorAsync)));
        }
        else if (conflict is null && list.Items.FirstOrDefault(item => item.Key == _selectedTask) is { } active)
            yield return PaneControl.For<TaskNotes, TaskNotesData>("task-notes", PaneRegion.Detail,
                new(active.Fields.Title, sourceLabel, active.Fields.Notes, DetailStatus(active, today),
                    CanWrite(source, active) ? CompletionButton(source, active) : null,
                    CanWrite(source, active) ? EditButton(source, active) : null) { Link = active.Link });
    }

    // One line per row: "Overdue" already implies incomplete, and incomplete rows without a due date need no line.
    private static PaneStatus? RowStatus(TaskItem task, DateOnly? due, DateOnly today) => task.IsCompleted
        ? new("Completed", StatusTone.Success)
        : due is not { } date ? null
        : date < today ? new($"Overdue · {ShortDate(date)}", StatusTone.Warning)
        : new(date == today ? "Due today" : $"Due {ShortDate(date)}", StatusTone.Neutral);

    private PaneStatus DetailStatus(TaskItem task, DateOnly today)
    {
        var due = task.Fields.Due?.InTimeZone(_zone);
        var state = task.IsCompleted ? "Completed" : due < today ? "Overdue" : null;
        var date = due is { } value ? $"Due {value:d}" : task.IsCompleted ? null : "No due date";
        var tone = task.IsCompleted ? StatusTone.Success : due < today ? StatusTone.Warning : StatusTone.Neutral;
        return new(string.Join(" · ", new[] { state, date }.OfType<string>()), tone);
    }

    private static string ShortDate(DateOnly date) => date.ToString("MMM d", System.Globalization.CultureInfo.CurrentCulture);

    private PaneButton EditButton(TaskSourceSnapshot source, TaskItem task) =>
        new("Edit", Bind((source.Source, task), EditTaskAsync)) { AccessibleLabel = $"Edit {task.Fields.Title}" };

    private PaneButton CompletionButton(TaskSourceSnapshot source, TaskItem task, string? label = null)
    {
        var action = task.IsCompleted ? TaskWriteAction.Reopen : TaskWriteAction.Complete;
        return new(label ?? action.ToString(), Bind((source.Source, task), ToggleTaskAsync))
        {
            AccessibleLabel = label ?? $"{action} {task.Fields.Title}"
        };
    }

    private TaskAccountGroup DescribeAccount(TaskSourceSnapshot source)
    {
        var alias = source.Source.AccountAlias;
        var status = CurrentStatus(source);
        var refreshing = IsRefreshing(source);
        var text = refreshing ? "Refreshing tasks…" : IsWriting(source.Source) ? "Saving task change…" : status switch
        {
            TaskSourceStatus.Fresh when source.Lists.Count == 0 => "No task lists.",
            TaskSourceStatus.Fresh => "Up to date.",
            TaskSourceStatus.Stale => "Refresh failed. Showing the last saved tasks.",
            TaskSourceStatus.Unavailable => "Tasks are unavailable.",
            TaskSourceStatus.Reconnect => "Reconnect this account to see tasks.",
            TaskSourceStatus.OutcomeUnconfirmed => "A previous change could not be confirmed. Refresh to check for updates.",
            _ => "Not refreshed yet."
        };
        if (_queueFailures.Contains(alias))
            text += " The refresh could not be queued.";

        var freshness = source.LastGoodAt is { } lastGood
            ? $"Last refreshed {SourceRefresh.Age(Clock.GetUtcNow() - lastGood)}." : null;
        var action = status == TaskSourceStatus.Reconnect ? AccountsLink("Reconnect in Accounts settings")
            : new PaneButton("Refresh", Bind(source.Source, RefreshAsync))
            {
                Kind = PaneActionKind.Refresh, Busy = refreshing, Disabled = IsWriting(source.Source),
                AccessibleLabel = $"Refresh tasks for {source.DisplayName}"
            };
        var lists = VisibleLists(source);
        if (source.IsReadOnlySource && lists.Count == 0)
            text = $"Read-only source. {text}";
        return new(alias, source.DisplayName, text, freshness, lists, action);
    }

    private PaneButton AccountsLink(string text) =>
        new(text, default) { Href = Routes.Href(AccountSetupLinks.AccountsDestination), SameTab = true };

    private PaneButton ChangeAccessLink(string alias) => AccountsLink("Change access in Accounts") with
    {
        Href = Routes.Href(AccountSetupLinks.Account(alias)) is { } account
            ? $"{account}?accounts=change&account={Uri.EscapeDataString(alias)}&addAccess={TasksAccountAccess.WriteId}"
            : null
    };

    private bool IsWriting(TaskSourceKey source) => _write is { Progress.IsTerminal: false } write && write.Request.Source == source;

    private bool CanWrite(TaskSourceSnapshot source) =>
        source.Source.OwnerId == Context.OwnerId && source.HasWriteGrant &&
        CurrentStatus(source) == TaskSourceStatus.Fresh && !IsRefreshing(source) &&
        _write is not { Progress.IsTerminal: false };

    private bool CanWrite(TaskSourceSnapshot source, TaskItem task) =>
        CanWrite(source) && !_submitting && !string.IsNullOrEmpty(task.Version) &&
        ConflictFor(source.Source, task.Key) is null;

    private TaskWriteRequest? ConflictFor(TaskSourceKey source, TaskKey? key) =>
        key is not null && _write is { Progress.ErrorCode: TaskJobKinds.WriteConflict } failed &&
        failed.Request.Source == source && failed.Request.List == key.List && failed.Request.TaskId == key.TaskId
            ? failed.Request : null;

    private WorkItemProgress? LatestRefresh(TaskSourceSnapshot source) =>
        SourceRefresh.LatestSync(Context.WorkItems, TaskJobKinds.Refresh, source.Source.AccountAlias);

    private TaskSourceStatus CurrentStatus(TaskSourceSnapshot source) =>
        source.Status == TaskSourceStatus.NotRefreshed && LatestRefresh(source)?.Status == WorkItemStatus.Failed
            ? TaskSourceStatus.Unavailable : source.Status;

    private bool IsRefreshing(TaskSourceSnapshot source) =>
        _queuing.Contains(source.Source.AccountAlias) || LatestRefresh(source) is { IsTerminal: false };

    private static IReadOnlyList<TaskListSnapshot> VisibleLists(TaskSourceSnapshot source) =>
        source.Status is TaskSourceStatus.Reconnect or TaskSourceStatus.Unavailable ? [] : source.Lists;

    private (TaskSourceSnapshot Source, TaskListSnapshot List)? Selection()
    {
        var source = _data?.Sources.FirstOrDefault(source => source.Source == _selectedSource);
        return source is not null && VisibleLists(source).FirstOrDefault(list => list.List.Key == _selectedList) is { } list
            ? (source, list) : null;
    }

    private Task SelectListAsync(TaskListKey key)
    {
        if (_data?.Sources.FirstOrDefault(source => VisibleLists(source).Any(list => list.List.Key == key)) is { } source
            && (key != _selectedList || source.Source != _selectedSource))
        {
            _selectedList = key;
            _selectedSource = source.Source;
            ClearTaskSelection();
            if (_editor is { } editor && editor.Source == source.Source && editor.List == key)
            {
                _selectedTask = editor.Original?.Key;
                ShowDetail();
            }
        }
        return Task.CompletedTask;
    }

    private Task SelectTaskAsync(TaskKey key)
    {
        if (Selection()?.List.Items.Any(item => item.Key == key && (_showCompleted || !item.IsCompleted)) == true)
        {
            _selectedTask = key;
            ShowDetail();
        }
        return Task.CompletedTask;
    }

    private Task ToggleCompletedAsync()
    {
        _showCompleted = !_showCompleted;
        if (!_showCompleted && Selection()?.List.Items.Any(item => item.Key == _selectedTask && item.IsCompleted) == true)
            ClearTaskSelection();
        return Task.CompletedTask;
    }

    private void ClearTaskSelection()
    {
        _selectedTask = null;
        CloseDetail();
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _loadFailed = false;
            _data = data;
            if (Selection() is not { } selected)
            {
                ClearTaskSelection();
                var first = data.Sources.FirstOrDefault(source => VisibleLists(source).Count > 0);
                _selectedSource = first?.Source;
                _selectedList = first is null ? null : VisibleLists(first)[0].List.Key;
            }
            else if (_selectedTask is { } key && _editor?.Original?.Key != key &&
                !selected.List.Items.Any(item => item.Key == key))
            {
                ClearTaskSelection();
            }
            ApplyDestination();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load saved Tasks data ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
            {
                _loadFailed = true;
                _data = null;
                ClearTaskSelection();
            }
        }
    }

    private async Task RefreshAsync(TaskSourceKey key)
    {
        var alias = key.AccountAlias;
        if (_data?.Sources.FirstOrDefault(source => source.Source == key) is not { } source
            || CurrentStatus(source) == TaskSourceStatus.Reconnect || IsRefreshing(source) || IsWriting(key) || !_queuing.Add(alias))
            return;
        _queueFailures.Remove(alias);
        try
        {
            await Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"), "Tasks", $"Refresh tasks: {source.DisplayName}",
                Kind: TaskJobKinds.Refresh, ConnectionAlias: alias), Lifetime);
            if (!Lifetime.IsCancellationRequested)
                await Context.JobsChanged.InvokeAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException || Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot queue a Tasks refresh ({FailureType}).", ex.GetType().Name);
            _queueFailures.Add(alias);
        }
        finally
        {
            _queuing.Remove(alias);
        }
    }

    private Task NewTaskAsync((TaskSourceKey Source, TaskListKey List) target)
    {
        if (Selection() is { } value && value.Source.Source == target.Source &&
            value.List.List.Key == target.List && CanWrite(value.Source) && !_submitting)
        {
            if (_editor is not { Original: null } editor || editor.Source != target.Source || editor.List != target.List)
                _editor = new(target.Source, target.List, null, new("", null, null));
            _selectedTask = null;
            _writeError = null;
            ShowDetail();
        }
        return Task.CompletedTask;
    }

    private Task EditTaskAsync((TaskSourceKey Source, TaskItem Item) target)
    {
        if (SelectedTask(target.Source, target.Item) is { } source && CanWrite(source, target.Item))
        {
            if (_editor?.Source != target.Source || _editor.Original?.Key != target.Item.Key)
                _editor = new(target.Source, target.Item.Key.List, target.Item, target.Item.Fields);
            _selectedTask = target.Item.Key;
            _writeError = null;
            ShowDetail();
        }
        return Task.CompletedTask;
    }

    private TaskSourceSnapshot? SelectedTask(TaskSourceKey source, TaskItem task) =>
        Selection() is { } selected && source == selected.Source.Source &&
        selected.List.Items.Any(item => item.Key == task.Key && item.Version == task.Version) ? selected.Source : null;

    private Task ToggleTaskAsync((TaskSourceKey Source, TaskItem Item) target) =>
        SelectedTask(target.Source, target.Item) is { } source && CanWrite(source) && !_submitting
            ? QueueWriteAsync(new(target.Source, target.Item.Key.List,
                target.Item.IsCompleted ? TaskWriteAction.Reopen : TaskWriteAction.Complete,
                TaskId: target.Item.Key.TaskId, Version: target.Item.Version))
            : Task.CompletedTask;

    private Task UpdateDraftAsync(TaskDraft draft)
    {
        if (_editor is { } editor && !_submitting && !IsWriting(editor.Source))
            _editor = editor with { Draft = draft };
        return Task.CompletedTask;
    }

    private Task SaveDraftAsync()
    {
        if (_editor is not { Unconfirmed: false } editor || Selection() is not { } selected ||
            editor.Source != selected.Source.Source || editor.List != selected.List.List.Key || !CanWrite(selected.Source) || _submitting ||
            ConflictFor(editor.Source, editor.Original?.Key) is not null)
            return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(editor.Draft.Title))
        {
            _writeError = "Enter a title for the task.";
            return Task.CompletedTask;
        }
        return QueueWriteAsync(new(editor.Source, editor.List, editor.Original is null ? TaskWriteAction.Create : TaskWriteAction.Edit,
            editor.Draft, editor.Original?.Key.TaskId, editor.Original?.Version));
    }

    private Task RebaseDraftAsync(TaskItem current)
    {
        if (_editor is not { Original: { } previous } editor || previous.Key != current.Key ||
            SelectedTask(editor.Source, current) is not { } source || !CanWrite(source) || _submitting)
            return Task.CompletedTask;

        _editor = editor with
        {
            Original = current,
            Draft = new(
                editor.Draft.Title == previous.Fields.Title ? current.Fields.Title : editor.Draft.Title,
                editor.Draft.Notes == previous.Fields.Notes ? current.Fields.Notes : editor.Draft.Notes,
                Nullable.Equals(editor.Draft.Due, previous.Fields.Due) ? current.Fields.Due : editor.Draft.Due)
        };
        _write = null;
        return Task.CompletedTask;
    }

    private Task DismissConflictAsync(TaskWriteRequest request)
    {
        if (_write is { Progress.ErrorCode: TaskJobKinds.WriteConflict } failed && failed.Request == request)
            _write = null;
        return Task.CompletedTask;
    }

    private Task CloseEditorAsync()
    {
        if (_editor is { } editor && (_submitting || IsWriting(editor.Source)))
            return Task.CompletedTask;

        _editor = null;
        _writeError = null;
        if (_selectedTask is null)
            CloseDetail();
        return Task.CompletedTask;
    }

    private async Task QueueWriteAsync(TaskWriteRequest request)
    {
        _submitting = true;
        _writeError = null;
        WorkItemProgress progress;
        try
        {
            progress = await Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"), "Tasks", $"{request.Action} task",
                Kind: TaskJobKinds.Write, ConnectionAlias: request.Source.AccountAlias) { Input = request }, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is InvalidOperationException || Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot confirm queueing a Tasks change ({FailureType}).", ex.GetType().Name);
            if (ex is InvalidOperationException)
                _writeError = "Could not queue the task change. Check that the account still allows task changes.";
            else
            {
                _writeError = "Could not confirm the task change was queued. Check the Queue before submitting again.";
                if (request.Action == TaskWriteAction.Create && _editor is { } editor &&
                    editor.Source == request.Source && editor.List == request.List && editor.Original is null)
                    _editor = editor with { Unconfirmed = true };
            }
            return;
        }
        finally
        {
            _submitting = false;
        }
        if (!Lifetime.IsCancellationRequested)
        {
            await ObserveWriteAsync(request, progress);
            await Context.JobsChanged.InvokeAsync();
        }
    }

    private async Task ObserveWriteAsync(TaskWriteRequest request, WorkItemProgress progress)
    {
        _write = new(request, progress);
        if (!progress.IsTerminal)
            return;
        if (_editor is { } editor && editor.Source == request.Source && editor.List == request.List &&
            editor.Original?.Key.TaskId == request.TaskId && request.Action is TaskWriteAction.Create or TaskWriteAction.Edit)
        {
            if (progress.Status == WorkItemStatus.Completed)
            {
                _editor = null;
                if (request.Action == TaskWriteAction.Create && _selectedList == request.List)
                    CloseDetail();
            }
            else if (request.Action == TaskWriteAction.Create &&
                (progress.Status == WorkItemStatus.Cancelled || progress.ErrorCode is null or TaskJobKinds.WriteUnconfirmed or "lease_expired"))
                _editor = editor with { Unconfirmed = true };
        }
        if (progress.ErrorCode == TaskJobKinds.WriteConflict && _selectedSource == request.Source && _selectedList == request.List)
        {
            _selectedTask = new(request.List, request.TaskId!);
            ShowDetail();
        }
        await LoadAsync();
    }
}
