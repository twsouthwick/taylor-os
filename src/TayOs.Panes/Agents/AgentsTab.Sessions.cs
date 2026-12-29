using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Agents.Sessions;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Agents;

public sealed partial class AgentsTab
{
    private ICopilotSessionsPaneSource? SessionsSource => User?.Features.Get<ICopilotSessionsPaneSource>();
    [Inject] private TimeProvider Clock { get; set; } = default!;

    private IReadOnlyList<CopilotSessionSummary> _sessions = [];
    private int? _loadedFor;
    private int _loadVersion;
    private CopilotSessionFilter _filter = CopilotSessionFilter.All;
    private Guid? _selectedId;
    private bool _loading = true;
    private bool _unavailable;

    private Task UpdateSessionsAsync()
    {
        var jobs = JobsVersion(Context.WorkItems);
        if (_loadedFor != jobs)
        {
            _loadedFor = jobs;
            return LoadSessionsAsync();
        }
        return Task.CompletedTask;
    }

    private IEnumerable<PaneControl> SessionControls()
    {
        yield return PaneControl.For<CopilotSessionRail, CopilotSessionRailData>("session-filters", PaneRegion.Rail,
            new(_sessions, _filter, Handle<CopilotSessionFilter>(filter => Run(() => _filter = filter))));

        if (_loading)
        {
            yield return new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading agent sessions…");
        }
        else if (_unavailable && _sessions.Count == 0)
        {
            yield return new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Agent sessions are temporarily unavailable.", new("Try again", Handle(RetrySessionsAsync)));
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
                    ? "No agent sessions yet. Sessions appear here when a job runs an agent."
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

    private Task RetrySessionsAsync()
    {
        _loading = true;
        return LoadSessionsAsync();
    }

    private async Task LoadSessionsAsync()
    {
        if (SessionsSource is not { } source)
            return;

        // A newer load may finish first; an older response must not replace it.
        var version = ++_loadVersion;
        try
        {
            var sessions = await source.ListAsync(Lifetime);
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
            Logger.LogWarning("Could not load agent sessions ({ExceptionType}).", exception.GetType().Name);
            if (version == _loadVersion)
            {
                _unavailable = true;
                _loading = false;
            }
        }
    }

    private void SelectSession(Guid id)
    {
        _selectedId = id;
        ShowDetail();
    }
}
