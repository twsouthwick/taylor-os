using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Agents;

public sealed partial class AgentsTab : ControlPane
{
    private IUserAgents? Agents => User?.Features.Get<IUserAgents>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AgentsTab> Logger { get; set; } = default!;
    [Inject] private IEnumerable<ISettingsSection> Settings { get; set; } = default!;

    private AgentRunHistoryState? _history;

    // Each management view loads when first opened. Its state stays here, so switching views keeps drafts and pending actions.
    private BuiltInAgentsState? _builtIn;
    private PrivateAgentsState? _private;
    private AgentSchedulesState? _schedules;

    private AgentsView _defaultActivity;
    private AgentsView _view;
    private bool _viewInitialized;
    private PaneDestination? _destination;
    private int _selectedRunNode;
    private FocusRequest? _detailFocus;
    private FocusRequest? _privateFocus;
    private FocusRequest? _privateEditorFocus;
    private FocusRequest? _editorFocus;

    protected override string? Badge => _view == AgentsView.Sessions && SessionsSource is not null
        ? $"{_sessions.Count(s => s.IsActive)} active" : null;
    protected override string? RailSummary => _view == AgentsView.Sessions ? _filter.Label() : null;
    protected override string DetailBackLabel => _view == AgentsView.Sessions ? "Back to sessions" : "Back to run history";
    protected override EventCallback DetailBack => _view == AgentsView.History && Navigates
        ? Bind(Destination(AgentsView.History), Navigation!.Navigate.InvokeAsync)
        : default;

    private bool Navigates => Navigation is { Navigate.HasDelegate: true };

    protected override async Task OnInitializedAsync()
    {
        Watch(ChangeTopic.Jobs, () => _view == AgentsView.Sessions && SessionsSource is not null
            && Context.WorkItems.Any(job => !job.IsTerminal) ? LoadSessionsAsync() : Task.CompletedTask);

        _defaultActivity = SessionsSource is not null && (Agents is null
            || User is { } user && user.Features.Get<OwnerCopilotSessions>() is not null
                && await AgentsPaneView.RunsRequirement(Settings).ReadAsync(user, Failures, Logger, Lifetime) is false)
            ? AgentsView.Sessions : AgentsView.History;
    }

    protected override Task OnParametersSetAsync()
    {
        var destination = Navigation?.Current;
        if (!_viewInitialized || destination != _destination)
        {
            _viewInitialized = true;
            _destination = destination;
            var view = destination?.Section switch
            {
                AgentsPaneView.RunsSection => AgentsView.History,
                AgentsPaneView.SessionsSection => AgentsView.Sessions,
                AgentsPaneView.MyAgentsSection when destination.ItemId == AgentsPaneView.BuiltInSection => AgentsView.BuiltIn,
                AgentsPaneView.MyAgentsSection => AgentsView.Private,
                AgentsPaneView.SchedulesSection => AgentsView.Schedules,
                _ => _defaultActivity,
            };
            return ApplyViewAsync(view, destination);
        }

        return _view == AgentsView.Sessions && SessionsSource is not null ? UpdateSessionsAsync() : Task.CompletedTask;
    }

    // Route changes can select an item to read but never start or change work.
    private Task ApplyViewAsync(AgentsView view, PaneDestination? destination = null)
    {
        var switched = view != _view;
        if (switched)
        {
            CloseDetail();
            if (_view == AgentsView.Sessions)
                _loadedFor = null;
        }
        _view = view;

        if (view == AgentsView.Sessions && SessionsSource is not null)
        {
            if (destination is not null)
            {
                if (Guid.TryParseExact(destination.ItemId, "D", out var session))
                {
                    if (switched || _selectedId != session)
                        SelectSession(session);
                }
                else
                {
                    _selectedId = null;
                    CloseDetail();
                }
            }
            return UpdateSessionsAsync();
        }

        if (view == AgentsView.History && Agents is { } agents)
        {
            var firstVisit = _history is null;
            var history = EnsureHistory(agents);
            var list = firstVisit ? history.LoadListAsync() : Task.CompletedTask;
            if (Guid.TryParseExact(destination?.ItemId, "D", out var run))
            {
                _selectedRunNode = int.TryParse(destination?.SubItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var node) ? node : 0;
                if (switched || history.Selected != run)
                    ShowDetail();
                return history.Selected != run ? Task.WhenAll(list, history.SelectAsync(run)) : list;
            }
            if (destination is not null)
            {
                _selectedRunNode = 0;
                history.Deselect();
                CloseDetail();
            }
            return list;
        }

        return LoadManagementAsync(view);
    }

    private AgentRunHistoryState EnsureHistory(IUserAgents agents)
    {
        if (_history is null)
        {
            _history = new(agents.History, Failures, Logger, Lifetime);
            Watch(ChangeTopic.Jobs, _history.ReloadAsync);
        }
        return _history;
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var activity = _view is AgentsView.History or AgentsView.Sessions;
        yield return NavigationControl("agents-sections", PaneRegion.CommandInfo, "Agents sections",
            [("Activity", _defaultActivity, activity), ("My agents", AgentsView.Private, _view is AgentsView.Private or AgentsView.BuiltIn),
                ("Schedules", AgentsView.Schedules, _view == AgentsView.Schedules)]);

        if (activity && Agents is not null && SessionsSource is not null)
            yield return NavigationControl("activity-views", PaneRegion.Intro, "Activity views",
                [("Runs", AgentsView.History, _view == AgentsView.History), ("Agent sessions", AgentsView.Sessions, _view == AgentsView.Sessions)]);
        if (_view is AgentsView.Private or AgentsView.BuiltIn && Agents is not null)
            yield return NavigationControl("my-agents-views", PaneRegion.Intro, "My agents views",
                [("Private agents", AgentsView.Private, _view == AgentsView.Private), ("Built-in agents", AgentsView.BuiltIn, _view == AgentsView.BuiltIn)]);

        var controls = _view switch
        {
            AgentsView.History when _history is { } history => HistoryControls(history),
            AgentsView.Sessions when SessionsSource is not null => SessionControls(),
            AgentsView.BuiltIn when _builtIn is { } builtIn => BuiltInControls(builtIn),
            AgentsView.Private when _private is { } privateAgents => PrivateControls(privateAgents),
            AgentsView.Schedules when _schedules is { } schedules => ScheduleControls(schedules),
            _ => [new PaneStateControl("agents-view-unavailable", PaneRegion.Main, PaneStateKind.Empty, _view switch
            {
                AgentsView.History => "Agent runs aren't available.",
                AgentsView.Sessions => "Agent sessions aren't available.",
                AgentsView.Schedules => "Agent schedules aren't available.",
                _ => "Agent management isn't available.",
            })],
        };
        foreach (var control in controls)
        {
            yield return control;
        }
    }

    private PaneControl NavigationControl(string id, PaneRegion region, string label, IReadOnlyList<(string, AgentsView, bool)> items) =>
        PaneControl.For<AgentsNavigation, AgentsNavigationData>(id, region, new(label, items, Handle<AgentsView>(ShowAsync)));

    private IEnumerable<PaneControl> HistoryControls(AgentRunHistoryState history)
    {
        if (history.ListFailed)
        {
            yield return new PaneStateControl("history-load-failed", PaneRegion.Top, PaneStateKind.Error, history.Page is null
                ? "Agent history is temporarily unavailable."
                : "Couldn't refresh run history. Showing the last loaded runs.", new("Try again", Handle(history.LoadListAsync)));
        }
        else if (history.Page is null)
        {
            yield return new PaneStateControl("history-loading", PaneRegion.Top, PaneStateKind.Loading, "Loading agent runs…");
        }

        yield return PaneControl.For<RunHistory, RunHistoryData>("run-history", PaneRegion.Main,
            new(history.Page, history.Cursor is null, history.Selected,
                Handle<Guid>(id =>
                {
                    // The route already selects this run, so only reopen its detail, such as after switching views.
                    if (Navigates && history.Selected != id)
                    {
                        return Navigation!.Navigate.InvokeAsync(AgentsPaneView.Run(id));
                    }
                    if (history.Selected == id)
                    {
                        ShowDetail();
                        return Task.CompletedTask;
                    }
                    _selectedRunNode = 0;
                    ShowDetail();
                    return history.SelectAsync(id);
                }),
                Handle<long?>(history.PageAsync)));
        yield return PaneControl.For<RunDetail, RunDetailData>("run-detail", PaneRegion.Detail,
            new(history.Selected, history.Detail, history.DetailLoading, history.DetailFailed)
            {
                Focus = _detailFocus,
                Queued = history.RunQueued,
                Cancelling = history.Cancelling,
                CancelNotice = history.CancelNotice,
                CancelNoticeKind = history.CancelNoticeKind,
                OnRetry = Handle(history.RetryDetailAsync),
                OnCancel = Handle<Guid>(history.CancelAsync),
                OnBack = DetailBack,
            });
        if (history.Detail is { Tree: { } root, Run: var run })
        {
            yield return PaneControl.For<RunTree, RunTreeData>("run-tree", PaneRegion.Detail,
                new(run, root, _selectedRunNode, Handle<int>(node =>
                {
                    if (node != _selectedRunNode && Navigates)
                    {
                        return Navigation!.Navigate.InvokeAsync(AgentsPaneView.RunNode(run.Id, node));
                    }
                    _selectedRunNode = node;
                    return Task.CompletedTask;
                })));
        }
    }

    private IEnumerable<PaneControl> BuiltInControls(BuiltInAgentsState state)
    {
        if (state.Starting)
        {
            yield return new PaneStateControl("built-in-starting", PaneRegion.Top, PaneStateKind.Loading, "Starting agent run…");
        }
        if (state.Notice is { } notice)
        {
            yield return new PaneStateControl("built-in-notice", PaneRegion.Top, PaneStateKind.Error, notice);
        }

        var selected = state.Selected;
        yield return PaneControl.For<BuiltInAgents, BuiltInAgentsData>("built-in-agents", PaneRegion.Main,
            new(state.Page, selected, state.SelectedIndex, state.Selections, state.Approved, state.Starting,
                selected is not null && state.CanStart(selected), selected is not null && state.HasSources(selected))
            {
                OnRefresh = Handle(state.LoadAsync),
                OnSelect = Handle<int>(index => Run(() => state.Select(index))),
                OnSource = Handle<(string Id, string? Value)>(source => Run(() => state.SetSource(source.Id, source.Value))),
                OnApprove = Handle<bool>(approved => Run(() => state.Approve(approved))),
                OnStart = Handle(async () =>
                {
                    if (await state.StartAsync() is { } run)
                    {
                        await FollowRunAsync(run, queued: true);
                    }
                }),
                OnCopy = Handle(() => state.Copy() is { } copy ? CopyAsync(copy) : Task.CompletedTask),
            });

        if (selected is not null)
        {
            yield return PaneControl.For<AgentTree, AgentTreeData>("built-in-agent-tree", PaneRegion.Main,
                AgentTrees.ForBuiltIn(selected, state.Selections));
        }

        if (state.LoadFailed)
        {
            yield return new PaneStateControl("built-in-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Built-in agents are temporarily unavailable.", new("Try again", Handle(state.LoadAsync)));
        }
        else if (state.Page is null)
        {
            yield return new PaneStateControl("built-in-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading built-in agents…");
        }
        else if (state.Page.Agents.Count == 0)
        {
            yield return new PaneStateControl("no-built-in-agents", PaneRegion.Main, PaneStateKind.Empty, "No built-in agents are installed.");
        }
    }

    // The button that opened the editor is replaced by it, so focus moves to the agent name.
    private void OpenDraft(Action open)
    {
        open();
        _privateEditorFocus = new();
    }

    private IEnumerable<PaneControl> PrivateControls(PrivateAgentsState state)
    {
        if (state.Busy)
        {
            yield return new PaneStateControl("private-busy", PaneRegion.Top, PaneStateKind.Loading, "Working on your agent…");
        }
        if (state.Notice is { } notice)
        {
            yield return new PaneStateControl("private-notice", PaneRegion.Top, state.NoticeKind, notice);
        }

        var openEditor = Handle<Guid>(id =>
        {
            if (state.OpenEditor(id)) _privateEditorFocus = new();
            return Task.CompletedTask;
        });
        var draftTree = state.LoadError is null && state is { Page: { } page, Draft: { } draft }
            ? DraftSubagents.ForDraft(page, draft, state.PriorDraftCards) : null;

        yield return PaneControl.For<PrivateAgents, PrivateAgentsData>("private-agents", PaneRegion.Main,
            new(state.LoadError is null ? state.Page : null, state.Draft, state.Selected, state.Approved, state.ConfirmArchive, state.Busy,
                _privateFocus)
            {
                EditorFocus = _privateEditorFocus,
                SubagentError = state.SubagentError,
                Errors = state.Errors,
                ErrorFocus = state.ErrorFocus,
                DraftTree = draftTree,
                PendingEditor = state.PendingEditor?.Draft.Title,
                OnConfirmEditor = Handle<bool>(discard =>
                {
                    if (state.ConfirmOpenEditor(discard)) _privateEditorFocus = new();
                    return Task.CompletedTask;
                }),
                OnCreate = Handle(() => Run(() => OpenDraft(state.Create))),
                OnRefresh = Handle(async () =>
                {
                    await state.LoadAsync();
                    await state.RefreshReviewAsync();
                }),
                OnSelect = Handle<Guid>(id => Run(() => state.Select(id))),
                OnDuplicate = Handle<PrivateAgentDraft>(draft => Run(() => OpenDraft(() => state.Duplicate(draft)))),
                OnEdit = Handle<PrivateAgentDraft>(draft => Run(() => OpenDraft(() => state.Edit(draft)))),
                OnDraftChanged = Handle<Func<PrivateAgentDraft, PrivateAgentDraft>>(change => Run(() => state.Update(change))),
                OnSave = Handle(state.SaveAsync),
                OnCancelEdit = Handle(() => Run(state.CancelEdit)),
                OnApprove = Handle<bool>(approved => Run(() => state.Approve(approved))),
                OnConfirmArchive = Handle<bool>(confirm => Run(() => state.StartArchive(confirm))),
                OnArchive = Handle<PrivateAgentDraft>(draft => state.ArchiveAsync(draft.Id!.Value, draft.Revision!.Value)),
                OnStart = Handle<PrivateAgentDraft>(draft => state.StartAsync(draft.Id!.Value, draft.Revision!.Value)),
                Review = state.ReviewView,
                ReviewApproved = state.ReviewApproved,
                OnApproveReview = Handle<bool>(approved => Run(() => state.ApproveReview(approved))),
                OnReview = Handle(state.RequestReviewAsync),
                OnAcceptProposal = Handle<int>(index => Run(() => state.AcceptProposal(index))),
                OnDismissProposal = Handle<int>(index => Run(() => state.DismissProposal(index))),
            });

        if (draftTree is not null)
        {
            yield return PaneControl.For<AgentTree, AgentTreeData>("private-agent-tree", PaneRegion.Main, draftTree with
            {
                OnEdit = state.Busy ? default : openEditor,
            });
        }
        else if (state.LoadError is null && state.Selected is { Draft: { Id: not null, Revision: not null } } card)
        {
            yield return PaneControl.For<AgentTree, AgentTreeData>("private-agent-tree", PaneRegion.Main, AgentTrees.ForPrivate(card, state.Page!.Agents) with
            {
                OnEdit = state.Busy ? default : openEditor,
            });
        }

        if (state.LoadError is { } error)
        {
            yield return new PaneStateControl("private-load-failed", PaneRegion.Main, PaneStateKind.Error, error,
                new("Try again", Handle(state.LoadAsync)));
        }
        else if (state.Page is null)
        {
            yield return new PaneStateControl("private-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading your agents…");
        }
    }

    private IEnumerable<PaneControl> ScheduleControls(AgentSchedulesState state)
    {
        if (state.Busy)
        {
            yield return new PaneStateControl("schedules-busy", PaneRegion.Top, PaneStateKind.Loading, "Updating schedules…");
        }
        if (state.Notice is { } notice)
        {
            yield return new PaneStateControl("schedules-notice", PaneRegion.Top, state.NoticeKind, notice);
        }

        yield return PaneControl.For<AgentSchedules, AgentSchedulesData>("agent-schedules", PaneRegion.Main,
            new(state.LoadError is null ? state.Page : null, state.Draft, state.Preview, state.Enabling, state.Removing, state.Approved,
                state.Busy, _editorFocus)
            {
                OnCreate = Handle(() => Run(() =>
                {
                    state.Create();
                    _editorFocus = new();
                })),
                OnEdit = Handle<AgentScheduleDraft>(draft => Run(() =>
                {
                    state.Edit(draft);
                    _editorFocus = new();
                })),
                OnDraftChanged = Handle<Func<AgentScheduleDraft, AgentScheduleDraft>>(change => Run(() => state.Update(change))),
                OnCancelEdit = Handle(() => Run(state.CancelEdit)),
                OnPreview = Handle(state.PreviewAsync),
                OnSave = Handle(state.SaveAsync),
                OnStartEnable = Handle<AgentScheduleDraft>(draft => Run(() => state.StartEnable(draft))),
                OnCancelEnable = Handle(() => Run(state.CancelEnable)),
                OnApprove = Handle<bool>(approved => Run(() => state.Approve(approved))),
                OnEnable = Handle<AgentScheduleDraft>(state.EnableAsync),
                OnPause = Handle<AgentScheduleDraft>(state.PauseAsync),
                OnStartRemove = Handle<AgentScheduleDraft>(draft => Run(() => state.StartRemove(draft))),
                OnCancelRemove = Handle(() => Run(state.CancelRemove)),
                OnRemove = Handle<AgentScheduleDraft>(state.RemoveAsync),
                OnShowRun = Handle<Guid>(run => FollowRunAsync(run, queued: false)),
            });

        if (state.LoadError is { } error)
        {
            yield return new PaneStateControl("schedules-load-failed", PaneRegion.Main, PaneStateKind.Error, error,
                new("Try again", Handle(state.LoadAsync)));
        }
        else if (state.Page is null)
        {
            yield return new PaneStateControl("schedules-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading schedules…");
        }
    }

    private static PaneDestination Destination(AgentsView view) => view switch
    {
        AgentsView.History => new(AgentsPaneView.PaneId, AgentsPaneView.RunsSection),
        AgentsView.Sessions => new(AgentsPaneView.PaneId, AgentsPaneView.SessionsSection),
        AgentsView.Private => new(AgentsPaneView.PaneId, AgentsPaneView.MyAgentsSection),
        AgentsView.BuiltIn => new(AgentsPaneView.PaneId, AgentsPaneView.MyAgentsSection, ItemId: AgentsPaneView.BuiltInSection),
        AgentsView.Schedules => new(AgentsPaneView.PaneId, AgentsPaneView.SchedulesSection),
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };

    private Task ShowAsync(AgentsView view) => Navigates
        ? Navigation!.Navigate.InvokeAsync(Destination(view))
        : ApplyViewAsync(view);

    private Task LoadManagementAsync(AgentsView view)
    {
        if (Agents is not { } agents)
            return Task.CompletedTask;

        switch (view)
        {
            case AgentsView.BuiltIn when _builtIn is null:
                _builtIn = new(agents.BuiltIn, Failures, Logger, Lifetime);
                return _builtIn.LoadAsync();
            case AgentsView.Private when _private is null:
                _private = new(agents.PrivateAgents, Failures, Logger,
                    run => FollowRunAsync(run, queued: true), Lifetime);
                Watch([ChangeTopic.AgentDefinitions, ChangeTopic.AgentSchedules], _private.LoadAsync);
                Watch(ChangeTopic.Jobs, _private.RefreshReviewAsync);
                return _private.LoadAsync();
            case AgentsView.Schedules when _schedules is null:
                _schedules = new(agents.Schedules, Failures, Logger, Lifetime);
                Watch([ChangeTopic.AgentSchedules, ChangeTopic.AgentDefinitions, ChangeTopic.Jobs], _schedules.LoadAsync);
                return _schedules.LoadAsync();
            default:
                return Task.CompletedTask;
        }
    }

    private Task CopyAsync(BuiltInAgentCopy copy)
    {
        var load = ApplyViewAsync(AgentsView.Private);
        _privateFocus = new();
        return Task.WhenAll(load, _private!.CopyAsync(copy), ShowAsync(AgentsView.Private));
    }

    private async Task FollowRunAsync(Guid run, bool queued)
    {
        if (_view != AgentsView.History)
        {
            _detailFocus = new();
        }
        _view = AgentsView.History;
        _selectedRunNode = 0;
        ShowDetail();
        // Select first, so the route change for the same run keeps the queued notice.
        var follow = EnsureHistory(RequireUserFeature<IUserAgents>()).FollowAsync(run, queued);
        if (Navigates)
        {
            await Navigation!.Navigate.InvokeAsync(AgentsPaneView.Run(run));
        }
        await follow;
    }

    protected override void DisposeControls() => _history?.Dispose();

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
