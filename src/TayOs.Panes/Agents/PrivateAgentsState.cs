using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.Agents;

/// <summary>The owner's private agents, the selected agent and the unsaved draft, which survive view changes and reloads.</summary>
internal sealed class PrivateAgentsState(IPrivateAgents agents, IPaneFailures failures, ILogger logger,
    Func<Guid, Task> onStarted, CancellationToken lifetime)
{
    private int _loadVersion;
    private int _reviewVersion;
    private bool _reviewSettled;
    private Guid? _reviewDraftId;
    private readonly HashSet<int> _accepted = [];
    private readonly HashSet<int> _dismissed = [];

    public PrivateAgentsPage? Page { get; private set; }
    public PrivateAgentDraft? Draft { get; private set; }
    public Guid? SelectedId { get; private set; }
    public string? LoadError { get; private set; }
    public string? Notice { get; private set; }
    public PaneStateKind NoticeKind { get; private set; }
    public bool Approved { get; private set; }
    public bool ConfirmArchive { get; private set; }
    public bool Busy { get; private set; }
    public PrivateAgentException? SubagentError { get; private set; }
    public IReadOnlyList<PrivateAgentCard> PriorDraftCards { get; private set; } = [];

    /// <summary>Another agent whose editor was asked for while this draft has unsaved changes, until the owner confirms or keeps editing.</summary>
    public PrivateAgentCard? PendingEditor { get; private set; }
    private PrivateAgentDraft? _baseline;

    private bool _validated;

    /// <summary>The open draft's invalid fields, checked live once the owner has tried to save it.</summary>
    public IReadOnlyList<AgentEditorError> Errors => _validated && Draft is { } draft && Page is { } page
        ? AgentEditorValidation.Validate(page, draft) : [];

    /// <summary>Moves focus to the first invalid field after a save is refused.</summary>
    public FocusRequest? ErrorFocus { get; private set; }

    public bool HasUnsavedChanges => Draft is { } draft && (_baseline is null || !SameText(draft, _baseline));
    public bool CanChooseTemplate => Draft is { Id: null, Title: "", Instructions: "", Tools.Count: 0 } && !HasUnsavedChanges;

    /// <summary>The latest requested review. It's kept while the draft changes and while other views are open.</summary>
    public PrivateAgentReview? Review { get; private set; }
    public bool ReviewApproved { get; private set; }
    public string? ReviewLoadError { get; private set; }

    public PrivateAgentCard? Selected => Page?.Agents.FirstOrDefault(agent => agent.Draft.Id == SelectedId);

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var page = await agents.LoadAsync(lifetime);
            if (version == _loadVersion)
            {
                var previous = Selected;
                var priorBlocker = Page?.RunBlocked;
                if (Draft is { } draft && Page is { } prior)
                {
                    PriorDraftCards = [.. PriorDraftCards.Concat(prior.Agents)
                        .Where(card => (card.Draft.Id == draft.Id && card.Draft.Revision == draft.Revision)
                            || (DraftSubagents.PrivateTarget(card) is { } target
                                && draft.Subagents.Any(pin => pin.AgentId == target.AgentId && pin.Revision == target.Revision)))
                        .DistinctBy(card => (card.Draft.Id, card.Draft.Revision))];
                }
                Page = page;
                LoadError = null;
                if (previous?.Draft.Revision != Selected?.Draft.Revision || Selected is { Archived: true })
                {
                    Approved = ConfirmArchive = false;
                }
                if (priorBlocker != page.RunBlocked || Selected is { UnavailableTools.Count: > 0 } or { NeedsReview: true })
                {
                    Approved = false;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (PrivateAgentException error)
        {
            if (version == _loadVersion) LoadError = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not load private agents ({ExceptionType}).", error.GetType().Name);
            if (version == _loadVersion) LoadError = "Your agents are temporarily unavailable.";
        }
    }

    /// <summary>Opens a draft copied from a built-in agent, unless another draft or action is still open.</summary>
    public Task CopyAsync(BuiltInAgentCopy copy, bool replaceBlankDraft = false)
    {
        if (Draft is not null && (!replaceBlankDraft || !CanChooseTemplate))
        {
            NoticeKind = PaneStateKind.Notice;
            Notice = "Save or cancel the current draft before copying another agent.";
            return Task.CompletedTask;
        }
        if (Busy)
        {
            NoticeKind = PaneStateKind.Notice;
            Notice = "Wait for the current agent action to finish before copying another agent.";
            return Task.CompletedTask;
        }
        return PerformAsync(async ct => Edit(await agents.PrepareCopyAsync(copy, ct)));
    }

    public void Select(Guid id)
    {
        SelectedId = id;
        Approved = ConfirmArchive = false;
        Notice = null;
    }

    public void ClearSelection()
    {
        SelectedId = null;
        Approved = ConfirmArchive = false;
        Notice = null;
    }

    public void Create() => Edit(new(null, null, "", "", []));

    public void Duplicate(PrivateAgentDraft draft) => Edit(draft with { Id = null, Revision = null });

    public void Edit(PrivateAgentDraft draft)
    {
        Draft = _baseline = draft;
        PendingEditor = null;
        PriorDraftCards = [];
        SubagentError = null;
        _validated = false;
        ErrorFocus = null;
        Approved = ConfirmArchive = ReviewApproved = false;
        Notice = null;
        // Reopening the same agent keeps its review; any other draft starts without one.
        if (Review is not null && (draft.Id is null || draft.Id != _reviewDraftId))
        {
            ClearReview();
        }
        else if (Review is { } review)
        {
            // A reopened draft has its saved text, so proposals accepted before cancelling no longer apply.
            _accepted.RemoveWhere(index => Current(draft, review.Proposals[index]) != review.Proposals[index].After);
        }
    }

    public void Update(Func<PrivateAgentDraft, PrivateAgentDraft> change)
    {
        if (Draft is { } draft)
        {
            Draft = change(draft);
            SubagentError = null;
        }
    }

    public void CancelEdit()
    {
        Draft = _baseline = null;
        _validated = false;
        ErrorFocus = null;
        PendingEditor = null;
        PriorDraftCards = [];
        SubagentError = null;
        Notice = null;
    }

    public void Approve(bool approved) => Approved = approved;

    public void ApproveReview(bool approved) => ReviewApproved = approved;

    /// <summary>The review for the open draft, with whether the draft changed since and each proposal's state.</summary>
    public PrivateAgentReviewView? ReviewView => Draft is { } draft && Review is { } review && draft.Id == _reviewDraftId
        ? new(review, review.Error is null && !SameText(draft, Expected(review)),
            [.. review.Proposals.Select((proposal, index) => ProposalState(draft, proposal, index))], ReviewLoadError)
        : null;

    public Task RequestReviewAsync() => PerformAsync(async ct =>
    {
        if (Draft is not { } draft) return;
        var approved = ReviewApproved;
        ReviewApproved = false;
        var review = await agents.ReviewAsync(draft, approved, ct);
        ClearReview();
        Review = review;
        _reviewDraftId = draft.Id;
        // The review can finish before its Jobs change is watched, so read it once now.
        await RefreshReviewAsync();
    });

    /// <summary>Reads the review's progress and, once it finishes, its proposals.</summary>
    public async Task RefreshReviewAsync()
    {
        if (Review is not { } review || _reviewSettled) return;
        var version = ++_reviewVersion;
        try
        {
            var current = await agents.ReadReviewAsync(review.Id, lifetime);
            if (version != _reviewVersion || Review?.Id != review.Id) return;
            ReviewLoadError = null;
            if (current is null)
            {
                Review = review with { Error = "This review is no longer available. Request a new review." };
                _reviewSettled = true;
                return;
            }
            Review = current;
            _reviewSettled = current.Progress.IsTerminal || current.Error is not null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (PrivateAgentException error)
        {
            if (version == _reviewVersion) ReviewLoadError = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not read the agent review ({ExceptionType}).", error.GetType().Name);
            if (version == _reviewVersion) ReviewLoadError = "Couldn't refresh the review. It will update when the review changes.";
        }
    }

    /// <summary>Applies one proposal to the unsaved draft. Nothing is saved.</summary>
    public void AcceptProposal(int index)
    {
        if (Draft is not { } draft || ReviewView is not { } view || index < 0 || index >= view.Proposals.Count
            || view.Proposals[index] != PrivateAgentProposalState.Pending)
        {
            return;
        }
        if (Apply(draft, view.Review.Proposals[index]) is { } changed)
        {
            Draft = changed;
            _accepted.Add(index);
        }
    }

    public void DismissProposal(int index)
    {
        if (ReviewView is { } view && index >= 0 && index < view.Proposals.Count
            && view.Proposals[index] is PrivateAgentProposalState.Pending or PrivateAgentProposalState.Changed)
        {
            _dismissed.Add(index);
        }
    }

    private void ClearReview()
    {
        Review = null;
        ReviewLoadError = null;
        _reviewDraftId = null;
        _reviewSettled = false;
        _reviewVersion++;
        _accepted.Clear();
        _dismissed.Clear();
    }

    private PrivateAgentProposalState ProposalState(PrivateAgentDraft draft, PrivateAgentProposal proposal, int index) =>
        _accepted.Contains(index) ? PrivateAgentProposalState.Accepted
        : _dismissed.Contains(index) ? PrivateAgentProposalState.Dismissed
        : Current(draft, proposal) == proposal.Before ? PrivateAgentProposalState.Pending
        : PrivateAgentProposalState.Changed;

    // The reviewed draft with the accepted proposals applied: what the draft is if the owner changed nothing else.
    private PrivateAgentDraft Expected(PrivateAgentReview review) => _accepted.Order()
        .Aggregate(review.Reviewed, (draft, index) => Apply(draft, review.Proposals[index]) ?? draft);

    private static string? Current(PrivateAgentDraft draft, PrivateAgentProposal proposal) => proposal.Field switch
    {
        PrivateAgentReviewField.Title => draft.Title,
        PrivateAgentReviewField.Instructions => draft.Instructions,
        PrivateAgentReviewField.SubagentDescription =>
            UniqueSubagent(draft, proposal.Subagent)?.Description,
        _ => null
    };

    // Proposals change only text; a subagent keeps its pinned agent, revision and sources.
    private static PrivateAgentDraft? Apply(PrivateAgentDraft draft, PrivateAgentProposal proposal) => proposal.Field switch
    {
        PrivateAgentReviewField.Title => draft with { Title = proposal.After },
        PrivateAgentReviewField.Instructions => draft with { Instructions = proposal.After },
        PrivateAgentReviewField.SubagentDescription when UniqueSubagent(draft, proposal.Subagent) is not null =>
            draft with
            {
                Subagents = [.. draft.Subagents.Select(subagent => subagent.FunctionName == proposal.Subagent
                    ? subagent with { Description = proposal.After } : subagent)]
            },
        _ => null
    };

    private static AgentSubagentDraft? UniqueSubagent(PrivateAgentDraft draft, string? name)
    {
        var matches = draft.Subagents.Where(subagent => subagent.FunctionName == name).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool SameText(PrivateAgentDraft draft, PrivateAgentDraft reviewed) =>
        draft.Title == reviewed.Title && draft.Instructions == reviewed.Instructions && draft.CardOutput == reviewed.CardOutput
        && draft.Tools.SequenceEqual(reviewed.Tools)
        && draft.Subagents.Count == reviewed.Subagents.Count && draft.Subagents.Zip(reviewed.Subagents).All(pair => SameSubagent(pair.First, pair.Second));

    // A reviewed draft is read back from JSON, so its source selections are compared by value.
    private static bool SameSubagent(AgentSubagentDraft draft, AgentSubagentDraft reviewed) =>
        draft with { Sources = reviewed.Sources } == reviewed
        && draft.Sources.Count == reviewed.Sources.Count
        && draft.Sources.All(source => reviewed.Sources.TryGetValue(source.Key, out var value) && value == source.Value);

    public void StartArchive(bool confirm) => ConfirmArchive = confirm;

    /// <summary>
    /// Opens the editor of the agent that holds a pin. An unchanged draft is replaced straight away; unsaved changes
    /// are kept until the owner confirms discarding them. Returns whether an editor was opened.
    /// </summary>
    public bool OpenEditor(Guid id, bool discard = false)
    {
        // An archive or other change can finish after the button was rendered.
        if (Busy || Page?.Agents.FirstOrDefault(agent => agent.Draft.Id == id) is not { Archived: false } holder)
        {
            return false;
        }
        if (Draft is { } draft)
        {
            if (draft.Id == id)
            {
                return true;
            }
            if (!discard && HasUnsavedChanges)
            {
                PendingEditor = holder;
                return false;
            }
        }
        Select(id);
        Edit(holder.Draft);
        return true;
    }

    /// <summary>Discards the unsaved draft and opens the pending editor, or keeps the draft. Returns whether an editor was opened.</summary>
    public bool ConfirmOpenEditor(bool discard)
    {
        var pending = PendingEditor;
        PendingEditor = null;
        return discard && pending?.Draft.Id is { } id && OpenEditor(id, discard: true);
    }

    public Task SaveAsync()
    {
        if (Draft is { } open && Page is { } page && AgentEditorValidation.Validate(page, open).Count > 0)
        {
            _validated = true;
            ErrorFocus = new();
            Notice = null;
            return Task.CompletedTask;
        }
        return PerformAsync(async ct =>
        {
            if (Draft is not { } draft) return;
            SubagentError = null;
            await agents.SaveAsync(draft, ct);
            Draft = _baseline = null;
            _validated = false;
            ErrorFocus = null;
            PendingEditor = null;
            PriorDraftCards = [];
            Notice = "Agent saved.";
            await LoadAsync();
        });
    }

    // The shown revision is sent, so a definition changed elsewhere since it was read isn't archived or run unseen.
    public Task ArchiveAsync(Guid id, int revision) => PerformAsync(async ct =>
    {
        Approved = false;
        await agents.ArchiveAsync(id, revision, ct);
        ConfirmArchive = false;
        Notice = "Agent archived.";
        await LoadAsync();
    });

    public Task StartAsync(Guid id, int revision) => PerformAsync(async ct =>
    {
        var approved = Approved;
        Approved = false;
        var run = await agents.StartAsync(id, revision, approved, ct);
        await onStarted(run);
    });

    private async Task PerformAsync(Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        Busy = true;
        Notice = null;
        NoticeKind = PaneStateKind.Notice;
        try
        {
            await action(lifetime);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (PrivateAgentException error)
        {
            if (Draft is { } draft && error.SubagentIndex is >= 0 && error.SubagentIndex < draft.Subagents.Count)
            {
                SubagentError = error;
            }
            else
            {
                NoticeKind = PaneStateKind.Error;
                Notice = error.Message;
            }
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not confirm private agent operation ({ExceptionType}).", error.GetType().Name);
            NoticeKind = PaneStateKind.Error;
            Notice = "Couldn't confirm the operation. Refresh your agents and check run history before trying again.";
        }
        finally
        {
            Busy = false;
        }
    }
}
