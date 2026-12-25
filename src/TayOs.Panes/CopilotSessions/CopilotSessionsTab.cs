using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.CopilotSessions;

public sealed class CopilotSessionsTab : ControlPane
{
    private ICopilotSessionsPaneSource Sessions => RequireUserFeature<ICopilotSessionsPaneSource>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<CopilotSessionsTab> Logger { get; set; } = default!;

    private IReadOnlyList<CopilotSessionSummary> _sessions = [];
    private int? _loadedFor;
    private int _loadVersion;
    private PaneDestination? _destination;
    private CopilotSessionFilter _filter = CopilotSessionFilter.All;
    private Guid? _selectedId;
    private bool _loading = true;
    private bool _unavailable;

    protected override string Badge => $"{_sessions.Count(s => s.IsActive)} active";
    protected override string RailSummary => _filter.Label();
    protected override string DetailBackLabel => "Back to sessions";

    protected override void OnInitialized()
    {
        // A running job may start its session without changing its progress, so reload on its job changes and polls.
        Watch(ChangeTopic.Jobs, () => Context.WorkItems.Any(job => !job.IsTerminal) ? LoadAsync() : Task.CompletedTask);
    }

    protected override async Task OnParametersSetAsync()
    {
        // Only a new destination selects its session, so dashboard refreshes don't undo the owner's own selection.
        if (Navigation?.Current is { } destination && destination != _destination)
        {
            _destination = destination;
            if (destination is { PaneId: CopilotSessionsPaneView.PaneId, ItemId: { } itemId } && Guid.TryParse(itemId, out var requested))
            {
                SelectSession(requested);
            }
        }

        // Sessions start and end with their job's attempt, so a change to the dashboard's jobs is the cue to refresh them.
        var jobs = JobsVersion(Context.WorkItems);
        if (_loadedFor != jobs)
        {
            _loadedFor = jobs;
            await LoadAsync();
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return PaneControl.For<CopilotSessionRail, CopilotSessionRailData>("session-filters", PaneRegion.Rail,
            new(_sessions, _filter, Handle<CopilotSessionFilter>(filter => Run(() => _filter = filter))));

        if (_loading)
        {
            yield return new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading Copilot sessions…");
        }
        else if (_unavailable && _sessions.Count == 0)
        {
            yield return new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Copilot sessions are temporarily unavailable.", new("Try again", Handle(ReloadAsync)));
        }
        else
        {
            if (_unavailable)
            {
                yield return new PaneStateControl("stale", PaneRegion.Top, PaneStateKind.Notice,
                    "Showing the last loaded sessions; they couldn't be refreshed.");
            }
            IReadOnlyList<CopilotSessionSummary> visible = [.. _sessions.Where(s => _filter.Matches(s))];
            yield return visible.Count == 0
                ? new PaneStateControl("no-sessions", PaneRegion.Main, PaneStateKind.Empty, _filter == CopilotSessionFilter.All
                    ? "No Copilot sessions yet. Sessions appear here when a job runs Copilot."
                    : $"No {_filter.Label().ToLowerInvariant()} sessions.")
                : PaneControl.For<CopilotSessionList, CopilotSessionListData>("sessions", PaneRegion.Main,
                    new(visible, Clock.GetUtcNow(), _selectedId,
                        Handle<CopilotSessionSummary>(session => Run(() => SelectSession(session.Id)))));
        }

        // Keyed by session, so selecting another session starts its output and live updates afresh.
        yield return PaneControl.For<CopilotSessionDetail, CopilotSessionDetailData>($"session-detail-{_selectedId}", PaneRegion.Detail,
            new(_selectedId));
    }

    private static int JobsVersion(IReadOnlyList<WorkItemProgress> jobs)
    {
        var hash = new HashCode();
        foreach (var job in jobs)
        {
            hash.Add(job.Id);
            hash.Add(job.Status);
            hash.Add(job.UpdatedAt);
        }
        return hash.ToHashCode();
    }

    private async Task ReloadAsync()
    {
        _loading = true;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        // A newer load may finish first; an older response must not replace it.
        var version = ++_loadVersion;
        try
        {
            var sessions = await Sessions.ListAsync(Lifetime);
            if (version == _loadVersion)
            {
                _sessions = CopilotSessionLabels.Ordered(sessions);
                _unavailable = false;
                _loading = false;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception))
        {
            Logger.LogWarning("Could not load Copilot sessions ({ExceptionType}).", exception.GetType().Name);
            if (version == _loadVersion)
            {
                _unavailable = true;
                _loading = false;
            }
        }
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private void SelectSession(Guid id)
    {
        _selectedId = id;
        ShowDetail();
    }
}
