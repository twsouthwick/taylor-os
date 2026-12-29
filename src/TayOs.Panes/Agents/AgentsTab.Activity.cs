using System.Globalization;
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
    private bool _sessionsLoading = true;
    private bool _sessionsUnavailable;

    // Filters and selection belong to the controller, so they survive reloads and returning from a narrow detail.
    private AgentActivityType _type;
    private AgentActivityTile? _tile;
    private AgentActivitySelection? _selection;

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

    // Route changes can select an item to read but never start or change work.
    private Task ApplyActivityAsync(PaneDestination? destination, bool switched)
    {
        var load = new List<Task>();
        if (Agents is { } agents && _history is null)
        {
            load.Add(RenderAfter(EnsureHistory(agents).LoadListAsync()));
        }
        if (SessionsSource is not null)
        {
            load.Add(RenderAfter(UpdateSessionsAsync()));
        }

        if (destination is not null)
        {
            var section = destination.Section;
            if (destination.ItemId is null)
            {
                // The legacy runs and sessions links open Activity filtered to their kind.
                if (section == AgentsPaneView.RunsSection && SessionsSource is not null && Agents is not null)
                    SetType(AgentActivityType.Runs);
                else if (section == AgentsPaneView.SessionsSection && SessionsSource is not null && Agents is not null)
                    SetType(AgentActivityType.Sessions);
                Deselect();
            }
            else if (section == AgentsPaneView.RunsSection && Guid.TryParseExact(destination.ItemId, "D", out var run) && _history is { } history)
            {
                _selectedRunNode = int.TryParse(destination.SubItemId, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var node) ? node : 0;
                var changed = _selection != new AgentActivitySelection(AgentActivityKind.Run, run);
                _selection = new(AgentActivityKind.Run, run);
                if (switched || changed)
                    ShowDetail();
                if (history.Selected != run)
                    load.Add(history.SelectAsync(run));
            }
            else if (section == AgentsPaneView.SessionsSection && Guid.TryParseExact(destination.ItemId, "D", out var session)
                && SessionsSource is not null)
            {
                if (switched || _selection != new AgentActivitySelection(AgentActivityKind.Session, session))
                    SelectSession(session);
            }
            else
            {
                Deselect();
            }
        }
        return Task.WhenAll(load);
    }

    // Each source shows as soon as it loads rather than waiting for the other.
    private async Task RenderAfter(Task load)
    {
        await load;
        StateHasChanged();
    }

    private void Deselect()
    {
        _selection = null;
        _selectedRunNode = 0;
        _history?.Deselect();
        CloseDetail();
    }

    private void SelectSession(Guid id)
    {
        _selection = new(AgentActivityKind.Session, id);
        _history?.Deselect();
        ShowDetail();
    }

    private void SetType(AgentActivityType type)
    {
        _type = type;
        _tile = null;
    }

    private void SetTile(AgentActivityTile tile)
    {
        if (_tile == tile)
        {
            SetType(AgentActivityType.All);
            return;
        }
        _type = tile.Type();
        _tile = tile;
    }

    private Task SelectItemAsync(AgentActivityItem item)
    {
        if (_selection == item.Selection)
        {
            // The route already selects this item, so only reopen its detail, such as after returning to the list.
            ShowDetail();
            return Task.CompletedTask;
        }
        if (Navigates)
        {
            return Navigation!.Navigate.InvokeAsync(item.Kind == AgentActivityKind.Run
                ? AgentsPaneView.Run(item.Id)
                : AgentsPaneView.Session(item.Id));
        }
        if (item.Kind == AgentActivityKind.Session)
        {
            SelectSession(item.Id);
            return Task.CompletedTask;
        }
        _selection = item.Selection;
        _selectedRunNode = 0;
        ShowDetail();
        return _history?.SelectAsync(item.Id) ?? Task.CompletedTask;
    }

    private IEnumerable<PaneControl> ActivityControls()
    {
        var history = _history;
        var runsAvailable = history is not null;
        var sessionsAvailable = SessionsSource is not null;
        var runs = history?.Runs ?? [];
        var items = AgentActivityLabels.Combine(runs, sessionsAvailable ? _sessions : []);

        yield return PaneControl.For<AgentActivitySummary, AgentActivitySummaryData>("activity-summary", PaneRegion.Intro,
            new(items.Count(item => item.NeedsAttention),
                runsAvailable ? items.Count(item => AgentActivityTile.RunsInProgress.Matches(item)) : null,
                sessionsAvailable ? items.Count(item => AgentActivityTile.LiveSessions.Matches(item)) : null,
                _tile, Handle<AgentActivityTile>(tile => Run(() => SetTile(tile))), Handle(() => Run(() => SetType(AgentActivityType.All)))));
        if (runsAvailable && sessionsAvailable)
        {
            yield return PaneControl.For<AgentActivityFilter, AgentActivityFilterData>("activity-filter", PaneRegion.Intro,
                new(_type, Handle<AgentActivityType>(type => Run(() => SetType(type)))));
        }

        // One source failing or loading never hides what the other already loaded.
        if (history is { ListFailed: true })
        {
            yield return new PaneStateControl("runs-load-failed", PaneRegion.Top, PaneStateKind.Error, history.Runs is null
                ? "Agent runs are temporarily unavailable."
                : "Couldn't refresh agent runs. Showing the last loaded runs.", new("Try again", Handle(history.LoadListAsync)));
        }
        if (history is { OlderFailed: true })
        {
            yield return new PaneStateControl("older-runs-load-failed", PaneRegion.Top, PaneStateKind.Error,
                "Couldn't load older runs.", new("Try again", Handle(history.LoadOlderAsync)));
        }
        if (sessionsAvailable && _sessionsUnavailable)
        {
            yield return new PaneStateControl("sessions-load-failed", PaneRegion.Top, PaneStateKind.Error, _sessions.Count == 0
                ? "Agent sessions are temporarily unavailable."
                : "Couldn't refresh agent sessions. Showing the last loaded sessions.", new("Try again", Handle(RetrySessionsAsync)));
        }

        var runsLoading = history is { Runs: null, ListFailed: false };
        var sessionsLoading = sessionsAvailable && _sessionsLoading;
        if (runsLoading || sessionsLoading)
        {
            yield return new PaneStateControl("activity-loading", PaneRegion.Top, PaneStateKind.Loading,
                runsLoading && sessionsLoading ? "Loading agent activity…"
                : runsLoading ? "Loading agent runs…" : "Loading agent sessions…");
        }

        IReadOnlyList<AgentActivityItem> visible = [.. items.Where(item => _type.Matches(item) && (_tile is not { } tile || tile.Matches(item)))];
        var hasOlderRuns = _type != AgentActivityType.Sessions && _tile is null && history?.NextCursor is not null;
        if (visible.Count > 0 || hasOlderRuns)
        {
            yield return PaneControl.For<AgentActivityList, AgentActivityListData>("activity-list", PaneRegion.Main,
                new(visible, Clock.GetUtcNow(), _selection, Handle<AgentActivityItem>(SelectItemAsync))
                {
                    HasOlderRuns = hasOlderRuns,
                    LoadingOlder = history?.LoadingOlder == true,
                    OnLoadOlder = history is null ? default : Handle(history.LoadOlderAsync),
                });
        }
        if (visible.Count == 0 && !runsLoading && !sessionsLoading)
        {
            var failedAll = (!runsAvailable || history!.ListFailed) && (!sessionsAvailable || _sessionsUnavailable);
            if (!failedAll || items.Count > 0)
            {
                yield return items.Count == 0
                    ? new PaneStateControl("no-activity", PaneRegion.Main, PaneStateKind.Empty,
                        "No agent activity yet. Runs and agent sessions appear here when your agents work.")
                    : new PaneStateControl("no-matching-activity", PaneRegion.Main, PaneStateKind.Empty, _tile is { } tile
                        ? $"Nothing matches {tile.Label()}."
                        : $"No {_type.Label().ToLowerInvariant()} yet.",
                        new("Show all activity", Handle(() => Run(() => SetType(AgentActivityType.All)))));
            }
        }

        switch (_selection)
        {
            case { Kind: AgentActivityKind.Run } when history is not null:
                foreach (var control in RunDetailControls(history))
                {
                    yield return control;
                }
                break;
            case { Kind: AgentActivityKind.Session, Id: var session }:
                // Keyed by session, so selecting another session starts its output and live updates afresh.
                yield return PaneControl.For<CopilotSessionDetail, CopilotSessionDetailData>($"session-detail-{session}", PaneRegion.Detail,
                    new(session));
                break;
            default:
                yield return PaneControl.For<AgentActivityEmptyDetail, AgentActivityEmptyDetailData>("activity-detail", PaneRegion.Detail, new());
                break;
        }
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
        _sessionsLoading = true;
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
                _sessions = sessions;
                _sessionsUnavailable = false;
                _sessionsLoading = false;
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
                _sessionsUnavailable = true;
                _sessionsLoading = false;
            }
        }
    }
}
