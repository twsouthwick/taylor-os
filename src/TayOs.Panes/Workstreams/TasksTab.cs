using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksTab : ControlPane
{
    private JobFilter _filter = JobFilter.All;
    private string? _selectedId;
    private PaneDestination? _destination;
    private WorkItemProgress? _selectedJob;
    private CancellationTokenSource? _selection;
    private int _readVersion;
    private bool _loading;

    protected override string Badge => $"{Context.WorkItems.Count(item => !item.IsTerminal)} in flight";
    protected override string RailSummary => _filter.Label();
    protected override string DetailBackLabel => "Back to jobs";
    protected override EventCallback DetailBack => Navigation is { Navigate.HasDelegate: true } navigation
        ? Bind(new PaneDestination(TasksPaneView.PaneId), navigation.Navigate.InvokeAsync)
        : default;

    protected override void OnInitialized() => Watch(ChangeTopic.Jobs, ReadSelectedJobAsync);

    protected override Task OnParametersSetAsync()
    {
        var destination = Navigation?.Current;
        if (destination == _destination)
            return Task.CompletedTask;

        _destination = destination;
        CancelSelection();
        _selectedJob = null;
        _loading = false;
        _selectedId = destination is { PaneId: TasksPaneView.PaneId } ? destination.ItemId : null;
        if (_selectedId is null)
        {
            CloseDetail();
            return Task.CompletedTask;
        }

        _selection = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _loading = Context.ReadJob is not null;
        ShowDetail();
        return ReadSelectedJobAsync();
    }

    private async Task ReadSelectedJobAsync()
    {
        if (_selectedId is not { } id || _selection is not { } selection || Context.ReadJob is not { } read)
            return;
        var ct = selection.Token;
        var version = ++_readVersion;
        try
        {
            var job = await read(id, ct);
            if (!ct.IsCancellationRequested && version == _readVersion)
            {
                _selectedJob = job;
                _loading = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void CancelSelection()
    {
        _selection?.Cancel();
        _selection?.Dispose();
        _selection = null;
    }

    protected override void DisposeControls() => CancelSelection();

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var visible = Context.WorkItems.Where(item => _filter.Matches(item)).ToArray();
        var selected = Context.ReadJob is null ? Context.WorkItems.FirstOrDefault(item => item.Id == _selectedId) : _selectedJob;

        yield return PaneControl.For<JobRail, JobRailData>("job-filters", PaneRegion.Rail,
            new(Context.WorkItems, _filter, Handle<JobFilter>(filter =>
            {
                _filter = filter;
                return Task.CompletedTask;
            })));
        yield return visible.Length == 0
            ? new PaneStateControl("no-jobs", PaneRegion.Main, PaneStateKind.Empty,
                _filter == JobFilter.All ? "No jobs yet." : $"No jobs in {_filter.Label()}.")
            : PaneControl.For<JobList, JobListData>("jobs", PaneRegion.Main,
                new(visible, _selectedId, Handle<WorkItemProgress>(item =>
                {
                    if (Navigation is { Navigate.HasDelegate: true } navigation)
                        return navigation.Navigate.InvokeAsync(PaneDestination.WorkstreamJob(item.Id));

                    _selectedId = item.Id;
                    ShowDetail();
                    return Task.CompletedTask;
                })));
        yield return PaneControl.For<JobDetail, JobDetailData>("job-detail", PaneRegion.Detail,
            new(selected, Handle<WorkItemProgress>(item => Context.Cancel.InvokeAsync(item)),
                Handle<WorkItemProgress>(item => Context.Retry.InvokeAsync(item)), Context.ReadJobLog, CardActions,
                _selectedId is not null, _loading));
    }
}
