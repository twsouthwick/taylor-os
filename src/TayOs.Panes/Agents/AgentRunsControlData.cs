using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.Agents;

public enum AgentsView
{
    History,
    Sessions,
    BuiltIn,
    Private,
    Schedules,
}

/// <summary>Asks a renderer to move keyboard focus once, after its next render. Remounting doesn't repeat the move.</summary>
public sealed class FocusRequest
{
    private bool _taken;

    public bool Take()
    {
        var first = !_taken;
        _taken = true;
        return first;
    }
}

public sealed record AgentsNavigationData(string Label, IReadOnlyList<(string Text, AgentsView View, bool Current)> Items,
    EventCallback<AgentsView> Select);

/// <param name="Newest">Whether the page is the newest runs rather than an older page.</param>
public sealed record RunHistoryData(AgentRunPage? Page, bool Newest, Guid? Selected,
    EventCallback<Guid> OnSelected, EventCallback<long?> OnPage);

public sealed record RunDetailData(Guid? Selected, AgentRunDetail? Detail, bool Loading, bool Failed)
{
    public FocusRequest? Focus { get; init; }
    public bool Queued { get; init; }
    public bool Cancelling { get; init; }
    public string? CancelNotice { get; init; }
    public PaneStateKind CancelNoticeKind { get; init; }
    public EventCallback OnRetry { get; init; }
    public EventCallback<Guid> OnCancel { get; init; }
    /// <summary>Returns to run history from an unavailable run, when the pane can navigate.</summary>
    public EventCallback OnBack { get; init; }
}

public sealed record RunTreeData(AgentRunSummary Run, AgentRunNode Root, int Selected, EventCallback<int> OnSelect);

/// <param name="Page">The loaded catalog, or null while it loads or after it fails.</param>
/// <param name="CanStart">Whether the selected agent can run with the current sources and approval.</param>
/// <param name="HasSources">Whether the required sources for the selected agent are chosen.</param>
public sealed record BuiltInAgentsData(BuiltInAgentsPage? Page, BuiltInAgentCard? Selected, int SelectedIndex,
    IReadOnlyDictionary<string, string> Sources, bool Approved, bool Starting, bool CanStart, bool HasSources)
{
    public EventCallback OnRefresh { get; init; }
    public EventCallback<int> OnSelect { get; init; }
    public EventCallback<(string Id, string? Value)> OnSource { get; init; }
    public EventCallback<bool> OnApprove { get; init; }
    public EventCallback OnStart { get; init; }
    public EventCallback OnCopy { get; init; }
}

/// <param name="Page">The loaded agents and tools, or null while they load or after they fail.</param>
/// <param name="Focus">Focuses the view, such as after a built-in agent is copied into a draft.</param>
public sealed record PrivateAgentsData(PrivateAgentsPage? Page, PrivateAgentDraft? Draft, PrivateAgentCard? Selected, bool Approved,
    bool ConfirmArchive, bool Busy, FocusRequest? Focus)
{
    /// <summary>Focuses the editor's agent name when the editor opens from elsewhere, such as the agent tree.</summary>
    public FocusRequest? EditorFocus { get; init; }
    public PrivateAgentException? SubagentError { get; init; }
    /// <summary>The open draft's invalid fields, shown once the owner has tried to save it.</summary>
    public IReadOnlyList<AgentEditorError> Errors { get; init; } = [];
    /// <summary>Focuses the first invalid field after a save is refused.</summary>
    public FocusRequest? ErrorFocus { get; init; }
    public AgentTreeData? DraftTree { get; init; }
    /// <summary>The title of another agent whose editor would discard this draft's unsaved changes, awaiting confirmation.</summary>
    public string? PendingEditor { get; init; }
    public EventCallback<bool> OnConfirmEditor { get; init; }
    public EventCallback OnCreate { get; init; }
    public EventCallback OnRefresh { get; init; }
    public EventCallback<Guid> OnSelect { get; init; }
    public EventCallback<PrivateAgentDraft> OnDuplicate { get; init; }
    public EventCallback<PrivateAgentDraft> OnEdit { get; init; }
    /// <summary>Applies a field change to the current draft, so changes sent before the next render all apply.</summary>
    public EventCallback<Func<PrivateAgentDraft, PrivateAgentDraft>> OnDraftChanged { get; init; }
    public EventCallback OnSave { get; init; }
    public EventCallback OnCancelEdit { get; init; }
    public EventCallback<bool> OnApprove { get; init; }
    public EventCallback<bool> OnConfirmArchive { get; init; }
    public EventCallback<PrivateAgentDraft> OnArchive { get; init; }
    public EventCallback<PrivateAgentDraft> OnStart { get; init; }
    /// <summary>The open draft's review, if one was requested for it.</summary>
    public PrivateAgentReviewView? Review { get; init; }
    public bool ReviewApproved { get; init; }
    public EventCallback<bool> OnApproveReview { get; init; }
    public EventCallback OnReview { get; init; }
    public EventCallback<int> OnAcceptProposal { get; init; }
    public EventCallback<int> OnDismissProposal { get; init; }
}

public enum PrivateAgentProposalState
{
    Pending,
    Accepted,
    Dismissed,
    /// <summary>The field no longer has the reviewed text, so the proposal can't be accepted.</summary>
    Changed
}

/// <param name="Outdated">Whether the draft changed since the review, apart from accepted proposals.</param>
/// <param name="Proposals">Each proposal's state, in the review's order.</param>
/// <param name="LoadError">Why the review's latest progress couldn't be read.</param>
public sealed record PrivateAgentReviewView(PrivateAgentReview Review, bool Outdated,
    IReadOnlyList<PrivateAgentProposalState> Proposals, string? LoadError);

/// <param name="Page">The loaded schedules, or null while they load or after they fail.</param>
/// <param name="EditorFocus">Focuses the editor's agent choice when the editor opens.</param>
public sealed record AgentSchedulesData(AgentSchedulesPage? Page, AgentScheduleDraft? Draft, AgentSchedulePreview? Preview,
    Guid? Enabling, Guid? Removing, bool Approved, bool Busy, FocusRequest? EditorFocus)
{
    public EventCallback OnCreate { get; init; }
    public EventCallback<AgentScheduleDraft> OnEdit { get; init; }
    /// <summary>Applies a field change to the current draft, so changes sent before the next render all apply.</summary>
    public EventCallback<Func<AgentScheduleDraft, AgentScheduleDraft>> OnDraftChanged { get; init; }
    public EventCallback OnCancelEdit { get; init; }
    public EventCallback OnPreview { get; init; }
    public EventCallback OnSave { get; init; }
    public EventCallback<AgentScheduleDraft> OnStartEnable { get; init; }
    public EventCallback OnCancelEnable { get; init; }
    public EventCallback<bool> OnApprove { get; init; }
    public EventCallback<AgentScheduleDraft> OnEnable { get; init; }
    public EventCallback<AgentScheduleDraft> OnPause { get; init; }
    public EventCallback<AgentScheduleDraft> OnStartRemove { get; init; }
    public EventCallback OnCancelRemove { get; init; }
    public EventCallback<AgentScheduleDraft> OnRemove { get; init; }
    public EventCallback<Guid> OnShowRun { get; init; }
}
