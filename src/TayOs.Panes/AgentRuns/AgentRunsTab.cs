using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

public sealed class AgentRunsTab : ControlPane
{
    private IUserAgents Agents => RequireUserFeature<IUserAgents>();
    private IAgentRunHistory Runs => Agents.History;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AgentRunsTab> Logger { get; set; } = default!;

    private AgentRunHistoryState _history = default!;

    // Each management view loads when first opened. Its state stays here, so switching views keeps drafts and pending actions.
    private BuiltInAgentsState? _builtIn;
    private PrivateAgentsState? _private;
    private AgentSchedulesState? _schedules;

    private AgentRunsView _view;
    private PaneDestination? _destination;
    private int _selectedRunNode;
    private FocusRequest? _detailFocus;
    private FocusRequest? _privateFocus;
    private FocusRequest? _privateEditorFocus;
    private FocusRequest? _editorFocus;

    protected override string DetailBackLabel => "Back to run history";
    protected override EventCallback DetailBack => Navigates
        ? Bind(new PaneDestination(AgentRunsPaneView.PaneId), Navigation!.Navigate.InvokeAsync)
        : default;

    private bool Navigates => Navigation is { Navigate.HasDelegate: true };

    protected override Task OnInitializedAsync()
    {
        _history = new(Runs, Failures, Logger, Lifetime);
        Watch(ChangeTopic.Jobs, _history.ReloadAsync);
        return _history.LoadListAsync();
    }

    // The route only selects a run to read; it never starts, cancels or changes one.
    protected override Task OnParametersSetAsync()
    {
        var destination = Navigation?.Current;
        if (destination == _destination)
        {
            return Task.CompletedTask;
        }

        _destination = destination;
        Guid? id = destination is { PaneId: AgentRunsPaneView.PaneId, ItemId: { } itemId } && Guid.TryParseExact(itemId, "D", out var parsed)
            ? parsed
            : null;
        if (id is not { } run)
        {
            _selectedRunNode = 0;
            _history.Deselect();
            CloseDetail();
            return Task.CompletedTask;
        }

        var sameRun = _view == AgentRunsView.History && _history.Selected == run;
        _view = AgentRunsView.History;
        _selectedRunNode = int.TryParse(destination?.SubItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var node) ? node : 0;
        if (sameRun)
        {
            return Task.CompletedTask;
        }
        ShowDetail();
        return _history.Selected == run ? Task.CompletedTask : _history.SelectAsync(run);
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return PaneControl.For<AgentRunsViewPicker, AgentRunsViewPickerData>("agent-runs-views", PaneRegion.CommandInfo,
            new(_view, Handle<AgentRunsView>(ShowAsync)));
        var controls = _view switch
        {
            AgentRunsView.BuiltIn => BuiltInControls(_builtIn!),
            AgentRunsView.Private => PrivateControls(_private!),
            AgentRunsView.Schedules => ScheduleControls(_schedules!),
            _ => HistoryControls(),
        };
        foreach (var control in controls)
        {
            yield return control;
        }
    }

    private IEnumerable<PaneControl> HistoryControls()
    {
        var history = _history;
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
                        return Navigation!.Navigate.InvokeAsync(AgentRunsPaneView.Run(id));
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
                        return Navigation!.Navigate.InvokeAsync(AgentRunsPaneView.RunNode(run.Id, node));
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
                DraftTree = draftTree,
                PendingEditor = state.PendingEditor?.Draft.Title,
                OnConfirmEditor = Handle<bool>(discard =>
                {
                    if (state.ConfirmOpenEditor(discard)) _privateEditorFocus = new();
                    return Task.CompletedTask;
                }),
                OnCreate = Handle(() => Run(state.Create)),
                OnRefresh = Handle(async () =>
                {
                    await state.LoadAsync();
                    await state.RefreshReviewAsync();
                }),
                OnSelect = Handle<Guid>(id => Run(() => state.Select(id))),
                OnDuplicate = Handle<PrivateAgentDraft>(draft => Run(() => state.Duplicate(draft))),
                OnEdit = Handle<PrivateAgentDraft>(draft => Run(() => state.Edit(draft))),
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

    private Task ShowAsync(AgentRunsView view)
    {
        _view = view;
        switch (view)
        {
            case AgentRunsView.BuiltIn when _builtIn is null:
                _builtIn = new(Agents.BuiltIn, Failures, Logger, Lifetime);
                return _builtIn.LoadAsync();
            case AgentRunsView.Private when _private is null:
                _private = new(Agents.PrivateAgents, Failures, Logger,
                    run => FollowRunAsync(run, queued: true), Lifetime);
                Watch([ChangeTopic.AgentDefinitions, ChangeTopic.AgentSchedules], _private.LoadAsync);
                Watch(ChangeTopic.Jobs, _private.RefreshReviewAsync);
                return _private.LoadAsync();
            case AgentRunsView.Schedules when _schedules is null:
                _schedules = new(Agents.Schedules, Failures, Logger, Lifetime);
                Watch([ChangeTopic.AgentSchedules, ChangeTopic.AgentDefinitions, ChangeTopic.Jobs], _schedules.LoadAsync);
                return _schedules.LoadAsync();
            default:
                return Task.CompletedTask;
        }
    }

    private Task CopyAsync(BuiltInAgentCopy copy)
    {
        var load = ShowAsync(AgentRunsView.Private);
        _privateFocus = new();
        return Task.WhenAll(load, _private!.CopyAsync(copy));
    }

    private async Task FollowRunAsync(Guid run, bool queued)
    {
        if (_view != AgentRunsView.History)
        {
            _detailFocus = new();
        }
        _view = AgentRunsView.History;
        _selectedRunNode = 0;
        ShowDetail();
        // Select first, so the route change for the same run keeps the queued notice.
        var follow = _history.FollowAsync(run, queued);
        if (Navigates)
        {
            await Navigation!.Navigate.InvokeAsync(AgentRunsPaneView.Run(run));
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
