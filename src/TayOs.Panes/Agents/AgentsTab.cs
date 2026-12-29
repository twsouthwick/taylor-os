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

    private AgentRunHistoryState? _history;

    // Each management view loads when first opened. Its state stays here, so switching views keeps drafts and pending actions.
    private BuiltInAgentsState? _builtIn;
    private PrivateAgentsState? _private;
    private AgentSchedulesState? _schedules;

    private AgentsView _view;
    private bool _viewInitialized;
    private PaneDestination? _destination;
    private int _selectedRunNode;
    private FocusRequest? _detailFocus;
    private FocusRequest? _privateFocus;
    private FocusRequest? _privateEditorFocus;
    private FocusRequest? _editorFocus;
    private bool _choosingTemplate;

    protected override string DetailBackLabel => "Back to activity";

    private bool Navigates => Navigation is { Navigate.HasDelegate: true };

    protected override void OnInitialized() =>
        Watch(ChangeTopic.Jobs, () => _view == AgentsView.Activity && SessionsSource is not null
            && Context.WorkItems.Any(job => !job.IsTerminal) ? LoadSessionsAsync() : Task.CompletedTask);

    protected override Task OnParametersSetAsync()
    {
        var destination = Navigation?.Current;
        if (!_viewInitialized || destination != _destination)
        {
            _viewInitialized = true;
            _destination = destination;
            var view = destination?.Section switch
            {
                AgentsPaneView.MyAgentsSection => AgentsView.Private,
                AgentsPaneView.SchedulesSection => AgentsView.Schedules,
                _ => AgentsView.Activity,
            };
            return ApplyViewAsync(view, destination);
        }

        return _view == AgentsView.Activity && SessionsSource is not null ? UpdateSessionsAsync() : Task.CompletedTask;
    }

    // Route changes can select an item to read but never start or change work.
    private Task ApplyViewAsync(AgentsView view, PaneDestination? destination = null)
    {
        var switched = view != _view;
        if (switched)
        {
            CloseDetail();
            if (_view == AgentsView.Activity)
                _loadedFor = null;
        }
        _view = view;

        if (view == AgentsView.Activity)
            return ApplyActivityAsync(destination, switched);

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
        yield return NavigationControl("agents-sections", PaneRegion.CommandInfo, "Agents sections",
            [("Activity", AgentsView.Activity, _view == AgentsView.Activity), ("My agents", AgentsView.Private, _view == AgentsView.Private),
                ("Schedules", AgentsView.Schedules, _view == AgentsView.Schedules)]);

        var controls = _view switch
        {
            AgentsView.Activity when Agents is not null || SessionsSource is not null => ActivityControls(),
            AgentsView.Private when _private is { } privateAgents => PrivateControls(privateAgents),
            AgentsView.Schedules when _schedules is { } schedules => ScheduleControls(schedules),
            _ => [new PaneStateControl("agents-view-unavailable", PaneRegion.Main, PaneStateKind.Empty, _view switch
            {
                AgentsView.Activity => "Agent activity isn't available.",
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

    private IEnumerable<PaneControl> RunDetailControls(AgentRunHistoryState history)
    {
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
                OnBack = Navigates ? Bind(Destination(AgentsView.Activity), Navigation!.Navigate.InvokeAsync) : default,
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

    private IEnumerable<PaneControl> BuiltInControls(BuiltInAgentsState state, string? runBlocked)
    {
        if (state.Selected is not { } selected) yield break;

        yield return PaneControl.For<BuiltInAgents, BuiltInAgentsData>("built-in-agents", PaneRegion.Main,
            new(selected, runBlocked, state.Selections, state.Approved, state.Busy,
                state.CanStart(selected, runBlocked), state.HasSources(selected), state.ConfirmRemove)
            {
                OnSource = Handle<(string Id, string? Value)>(source => Run(() => state.SetSource(source.Id, source.Value))),
                OnApprove = Handle<bool>(approved => Run(() => state.Approve(approved))),
                OnStart = Handle(async () =>
                {
                    if (await state.StartAsync(_private?.Page?.RunBlocked) is { } run)
                    {
                        await FollowRunAsync(run, queued: true);
                    }
                }),
                OnCopy = Handle(() => state.Copy() is { } copy ? CopyAsync(copy) : Task.CompletedTask),
                OnConfirmRemove = Handle<bool>(confirm => Run(() => state.ConfirmRemove = confirm)),
                OnRemove = Handle(() => SetBuiltInHiddenAsync(selected, hidden: true)),
            });

        yield return PaneControl.For<AgentTree, AgentTreeData>("built-in-agent-tree", PaneRegion.Main,
            AgentTrees.ForBuiltIn(selected, state.Selections));
    }

    // The button that opened the editor is replaced by it, so focus moves to the agent name.
    private void OpenDraft(Action open)
    {
        _choosingTemplate = false;
        _builtIn?.Select(null);
        open();
        _privateEditorFocus = new();
    }

    private IEnumerable<PaneControl> PrivateControls(PrivateAgentsState state)
    {
        var builtIn = _builtIn!;
        if (state.Busy)
        {
            yield return new PaneStateControl("private-busy", PaneRegion.Top, PaneStateKind.Loading, "Working on your agent…");
        }
        if (state.Notice is { } notice)
        {
            yield return new PaneStateControl("private-notice", PaneRegion.Top, state.NoticeKind, notice);
        }
        if (builtIn.Starting)
        {
            yield return new PaneStateControl("built-in-starting", PaneRegion.Top, PaneStateKind.Loading, "Starting agent run…");
        }
        if (builtIn.Notice is { } builtInNotice)
        {
            yield return new PaneStateControl("built-in-notice", PaneRegion.Top, PaneStateKind.Error, builtInNotice);
        }

        var openEditor = Handle<Guid>(id =>
        {
            if (state.OpenEditor(id)) _privateEditorFocus = new();
            return Task.CompletedTask;
        });
        var draftTree = state.LoadError is null && state is { Page: { } page, Draft: { } draft }
            ? DraftSubagents.ForDraft(page, draft, state.PriorDraftCards) : null;

        yield return PaneControl.For<PrivateAgents, PrivateAgentsData>("private-agents", PaneRegion.Main,
            new(state.LoadError is null ? state.Page : null, state.Draft, state.Selected, state.Approved, state.ConfirmArchive, state.Busy || builtIn.Busy,
                _privateFocus)
            {
                SelectedBuiltIn = builtIn.Selected,
                CanChooseTemplate = state.CanChooseTemplate,
                ChoosingTemplate = _choosingTemplate,
                OnChooseTemplate = Handle<bool>(choose => Run(() =>
                {
                    if (choose && !state.CanChooseTemplate) return;
                    _choosingTemplate = choose;
                    if (choose) _privateFocus = new();
                    else _privateEditorFocus = new();
                })),
                OnSelectBuiltIn = Handle<BuiltInAgentCard>(card => Run(() =>
                {
                    state.ClearSelection();
                    builtIn.Select(card);
                })),
                OnCopyTemplate = Handle<BuiltInAgentCard>(card => CopyAsync(new(card.Id, card.Version,
                    new Dictionary<string, string>()), fromTemplate: true)),
                OnRestoreBuiltIn = Handle<BuiltInAgentCard>(card => SetBuiltInHiddenAsync(card, hidden: false)),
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
                    await LoadMyAgentsAsync();
                    await state.RefreshReviewAsync();
                }),
                OnSelect = Handle<Guid>(id => Run(() =>
                {
                    builtIn.Select(null);
                    state.Select(id);
                })),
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
                new("Try again", Handle(LoadMyAgentsAsync)));
        }
        else if (state.Page is null)
        {
            yield return new PaneStateControl("private-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading your agents…");
        }

        if (state.LoadError is null && state.Draft is null)
        {
            foreach (var control in BuiltInControls(builtIn, state.Page?.RunBlocked)) yield return control;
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
        AgentsView.Activity => new(AgentsPaneView.PaneId, AgentsPaneView.ActivitySection),
        AgentsView.Private => new(AgentsPaneView.PaneId, AgentsPaneView.MyAgentsSection),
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
            case AgentsView.Private when _private is null:
                _builtIn = new(agents.BuiltIn, Failures, Logger, Lifetime);
                _private = new(agents.PrivateAgents, Failures, Logger,
                    run => FollowRunAsync(run, queued: true), Lifetime);
                Watch([ChangeTopic.AgentDefinitions, ChangeTopic.AgentSchedules], LoadMyAgentsAsync);
                Watch(ChangeTopic.Jobs, _private.RefreshReviewAsync);
                return LoadMyAgentsAsync();
            case AgentsView.Schedules when _schedules is null:
                _schedules = new(agents.Schedules, Failures, Logger, Lifetime);
                Watch([ChangeTopic.AgentSchedules, ChangeTopic.AgentDefinitions, ChangeTopic.Jobs], _schedules.LoadAsync);
                return _schedules.LoadAsync();
            default:
                return Task.CompletedTask;
        }
    }

    private async Task LoadMyAgentsAsync()
    {
        await _private!.LoadAsync();
        var page = _private.LoadError is null ? _private.Page : null;
        _builtIn!.Reconcile(page?.BuiltInAgents ?? [], page?.RunBlocked);
    }

    private async Task CopyAsync(BuiltInAgentCopy copy, bool fromTemplate = false)
    {
        if (fromTemplate && (!_choosingTemplate || !_private!.CanChooseTemplate)) return;
        var previous = _private!.Draft;
        await _private.CopyAsync(copy, replaceBlankDraft: fromTemplate);
        if (_private.Draft != previous)
        {
            _choosingTemplate = false;
            _builtIn!.Select(null);
            _privateEditorFocus = new();
        }
    }

    private async Task SetBuiltInHiddenAsync(BuiltInAgentCard card, bool hidden)
    {
        if (!hidden && (!_choosingTemplate || !_private!.CanChooseTemplate || !card.Hidden)) return;
        if (hidden && (!_builtIn!.ConfirmRemove || _builtIn.Selected is not { } selected
            || (selected.Id, selected.Version) != (card.Id, card.Version))) return;
        if (!await _builtIn!.SetHiddenAsync(card, hidden)) return;

        if (!hidden)
        {
            _private!.CancelEdit();
            _private.ClearSelection();
            _choosingTemplate = false;
            _builtIn.Select(card with { Hidden = false });
        }
        await LoadMyAgentsAsync();
        _privateFocus = new();
    }

    private async Task FollowRunAsync(Guid run, bool queued)
    {
        if (_view != AgentsView.Activity)
        {
            _detailFocus = new();
        }
        _view = AgentsView.Activity;
        _selection = new(AgentActivityKind.Run, run);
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
