using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

public sealed class TasksTab : ControlPane
{
    [Inject] private ITasksPaneInputs Inputs { get; set; } = default!;
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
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

    protected override string RailSummary => Selection() is { } selected
        ? $"{selected.Source.DisplayName} / {selected.List.List.Name}" : "Task lists";
    protected override string DetailBackLabel => "Back to tasks";

    protected override async Task OnInitializedAsync()
    {
        Watch(TaskChangeTopics.Sources(), LoadAsync);
        await LoadAsync();
    }

    protected override void OnParametersSet() => ApplyDestination();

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
                $"{gap.DisplayName} doesn't have Tasks access.", AccountsLink("Open Accounts settings"));

        if (data.Sources.Count == 0)
        {
            if (data.MissingAccess.Count == 0)
                yield return new PaneStateControl("tasks-no-sources", PaneRegion.Main, PaneStateKind.Empty,
                    "No accounts with Tasks access are connected.", AccountsLink("Open Accounts settings"));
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
                    "No task lists are available to browse yet. Check the account status under Task lists.");
            yield break;
        }

        var (source, list) = selected;
        var group = groups.First(group => group.Alias == source.Source.AccountAlias);
        if (CurrentStatus(source) != TaskSourceStatus.Fresh || IsRefreshing(source))
            yield return new PaneStateControl("task-list-status", PaneRegion.Top, PaneStateKind.Notice,
                $"{source.DisplayName}: {group.Status} {group.Freshness}".TrimEnd());

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), _zone).DateTime);
        var items = list.Items.Where(item => _showCompleted || !item.IsCompleted)
            .Select(item => (Item: item, Due: item.Fields.Due?.InTimeZone(_zone)))
            .OrderBy(row => row.Item.IsCompleted).ThenBy(row => row.Due ?? DateOnly.MaxValue)
            .ThenBy(row => row.Item.Fields.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var sourceLabel = $"{source.DisplayName} / {list.List.Name}";
        yield return new PaneListControl("tasks", PaneRegion.Main, sourceLabel, "task-items-title",
            items.Select(row => new PaneListRow(row.Item.Key, row.Item.Fields.Title,
                row.Due is { } due ? $"Due {due:d}" : null,
                Status: row.Item.IsCompleted ? new("Completed", StatusTone.Success)
                    : row.Due < today ? new("Overdue · Incomplete", StatusTone.Warning) : new("Incomplete", StatusTone.Neutral),
                Actions: [new("View notes", Bind(row.Item.Key, SelectTaskAsync))
                {
                    AccessibleLabel = $"View notes for {row.Item.Fields.Title}"
                }])).ToArray())
        {
            HeaderActions = [new(_showCompleted ? "Hide completed" : "Show completed", Handle(ToggleCompletedAsync))]
        };

        if (items.Length == 0 && CurrentStatus(source) == TaskSourceStatus.Fresh && !IsRefreshing(source))
            yield return new PaneStateControl("tasks-empty", PaneRegion.Main, PaneStateKind.Empty,
                list.Items.Count == 0 ? "This list has no tasks." : "This list has no incomplete tasks.");

        if (items.FirstOrDefault(row => row.Item.Key == _selectedTask).Item is { } active)
            yield return PaneControl.For<TaskNotes, TaskNotesData>("task-notes", PaneRegion.Detail,
                new(active.Fields.Title, sourceLabel, active.Fields.Notes));
    }

    private TaskAccountGroup DescribeAccount(TaskSourceSnapshot source)
    {
        var alias = source.Source.AccountAlias;
        var status = CurrentStatus(source);
        var refreshing = IsRefreshing(source);
        var text = refreshing ? "Refreshing tasks…" : status switch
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
                Kind = PaneActionKind.Refresh, Busy = refreshing, AccessibleLabel = $"Refresh tasks for {source.DisplayName}"
            };
        return new(alias, source.DisplayName, text, freshness, VisibleLists(source), action);
    }

    private PaneButton AccountsLink(string text) =>
        new(text, default) { Href = Routes.Href(new("accounts")), SameTab = true };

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
            else if (!selected.List.Items.Any(item => item.Key == _selectedTask && (_showCompleted || !item.IsCompleted)))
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
            || CurrentStatus(source) == TaskSourceStatus.Reconnect || IsRefreshing(source) || !_queuing.Add(alias))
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
}
