using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksTab : ControlPane
{
    private JobFilter _filter = JobFilter.All;
    private string? _selectedId;
    private PaneDestination? _destination;
    private string? _pendingDetailId;

    protected override string Badge => $"{Context.WorkItems.Count(item => !item.IsTerminal)} in flight";
    protected override string RailSummary => _filter.Label();
    protected override string DetailBackLabel => "Back to jobs";

    // Job logs can grow without changing the progress supplied by the dashboard.
    protected override void OnInitialized() => Watch(ChangeTopic.Jobs, () => Task.CompletedTask);

    protected override void OnParametersSet()
    {
        var destination = Navigation?.Current;
        if (destination != _destination)
        {
            _destination = destination;
            _pendingDetailId = null;
            if (destination is { PaneId: "workstreams", ItemId: { } jobId })
            {
                _filter = JobFilter.All;
                _selectedId = jobId;
                _pendingDetailId = jobId;
            }
        }

        if (_pendingDetailId is { } pending && Context.WorkItems.Any(item => item.Id == pending))
        {
            _pendingDetailId = null;
            ShowDetail();
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var visible = Context.WorkItems.Where(item => _filter.Matches(item)).ToArray();
        var selected = Array.Find(visible, item => item.Id == _selectedId);

        yield return PaneControl.For<JobRail, JobRailData>("job-filters", PaneRegion.Rail,
            new(Context.WorkItems, _filter, Handle<JobFilter>(filter =>
            {
                _pendingDetailId = null;
                _filter = filter;
                return Task.CompletedTask;
            })));
        yield return visible.Length == 0
            ? new PaneStateControl("no-jobs", PaneRegion.Main, PaneStateKind.Empty,
                _filter == JobFilter.All ? "No jobs yet." : $"No jobs in {_filter.Label()}.")
            : PaneControl.For<JobList, JobListData>("jobs", PaneRegion.Main,
                new(visible, _selectedId, Handle<WorkItemProgress>(item =>
                {
                    _pendingDetailId = null;
                    _selectedId = item.Id;
                    ShowDetail();
                    return Task.CompletedTask;
                })));
        yield return PaneControl.For<JobDetail, JobDetailData>("job-detail", PaneRegion.Detail,
            new(selected, Handle<WorkItemProgress>(item => Context.Cancel.InvokeAsync(item)),
                Handle<WorkItemProgress>(item => Context.Retry.InvokeAsync(item)), Context.ReadJobLog, CardActions));
    }
}
