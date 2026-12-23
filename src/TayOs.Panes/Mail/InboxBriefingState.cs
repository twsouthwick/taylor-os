using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Mail;

/// <summary>The saved briefing and review for one mounted Mail pane.</summary>
public sealed class InboxBriefingState(IInboxBriefingInputs inputs, IAgentOrchestratorService jobs, IPaneFailures failures, ILogger logger)
    : IDisposable
{
    private readonly Dictionary<string, BriefingOriginal?> _originals = new(StringComparer.Ordinal);
    private IReadOnlyList<WorkItemProgress> _workItems = [];
    private Guid? _owner;
    private string? _initialMailbox;
    private string? _previewId;
    private CancellationTokenSource? _operation;
    private bool _reloadRequested;
    private bool _loadFailed;
    private bool _disposed;

    public IReadOnlyList<PaneInboxMailbox> Mailboxes { get; private set; } = [];
    public InboxBriefing? Briefing { get; private set; }
    public InboxTriageStatus? Triage { get; private set; }
    public string? Alias { get; private set; }
    public string? Notice { get; private set; }
    public string? ReviewStatus { get; private set; }
    public string? RefreshStatus { get; private set; }
    public PaneCleanupPlan? Plan { get; private set; }
    public bool Busy => _operation is not null;
    public PaneInboxMailbox? Mailbox => Mailboxes.FirstOrDefault(mailbox => mailbox.Alias == Alias);
    public bool ReviewOpen => _previewId is not null;
    public bool CanReview => !Busy && !ReviewOpen && Mailbox?.CanMoveMail == true;

    public bool Active(JobKind kind) =>
        _workItems.Any(job => job.Kind == kind && job.ConnectionAlias == Alias && !job.IsTerminal);

    public bool TryGetOriginal(string id, out BriefingOriginal? original) => _originals.TryGetValue(id, out original);

    public Task SetInputsAsync(Guid? owner, string? initialMailbox, IReadOnlyList<WorkItemProgress> workItems)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (_owner != owner || _initialMailbox != initialMailbox)
        {
            if (_owner != owner)
            {
                Mailboxes = [];
            }
            _owner = owner;
            _initialMailbox = initialMailbox;
            Notice = null;
            _loadFailed = false;
            ResetMailbox(initialMailbox);
            CancelOperation();
        }
        // Pick up real job transitions during a read, not fresh projections of the same jobs from polling.
        if (Busy && !_reloadRequested && !ReferenceEquals(_workItems, workItems))
        {
            _reloadRequested = !BriefingJobs(_workItems).SequenceEqual(BriefingJobs(workItems));
        }
        _workItems = workItems;
        if (Busy)
        {
            return Task.CompletedTask;
        }
        return RunAsync(LoadAsync, clearNotice: false);
    }

    private IEnumerable<(string Id, JobKind Kind, WorkItemStatus Status, string Message, DateTimeOffset UpdatedAt)> BriefingJobs(
        IReadOnlyList<WorkItemProgress> workItems) => workItems
        .Where(job => job.Id == _previewId || (job.ConnectionAlias == Alias && job.Kind.IsAnyOf(
            MailJobKinds.SyncInbox, MailJobKinds.TriageInbox, MailJobKinds.DigestInboxBriefing, MailJobKinds.ApplyCleanupPlan)))
        .Select(job => (job.Id, job.Kind, job.Status, job.Message, job.UpdatedAt));

    public Task ChangeMailboxAsync(string? alias) => RunAsync(ct =>
    {
        ResetMailbox(alias);
        return LoadAsync(ct);
    });

    public Task RefreshAsync(Func<Task> jobsChanged) => RunAsync(async ct =>
    {
        var kind = Triage?.Enabled == true ? MailJobKinds.SyncInbox : MailJobKinds.DigestInboxBriefing;
        if (Alias is not { } alias || Active(kind)) return;
        CloseReview();
        var job = await jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "mail",
            kind == MailJobKinds.SyncInbox ? "Refresh Inbox" : "Refresh Inbox briefing", Kind: kind, ConnectionAlias: alias), ct);
        ct.ThrowIfCancellationRequested();
        RefreshStatus = job.Message;
        await jobsChanged();
    });

    public Task EditAsync(BriefingEdit edit, Func<Task> attentionChanged) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || Briefing is not { } briefing) return;
        var updated = await inputs.UpdateAsync(alias, briefing.Revision, edit, ct);
        ct.ThrowIfCancellationRequested();
        if (!updated)
        {
            Notice = "The briefing changed or is refreshing. Review the latest version and try again.";
        }
        else if (edit.Kind is BriefingEditKind.Handled or BriefingEditKind.NotForMe or BriefingEditKind.NeedsMe)
        {
            await attentionChanged();
        }
        ct.ThrowIfCancellationRequested();
        await LoadAsync(ct);
    });

    public Task ReviewAsync(BriefingCleanupScope scope, bool deleteFyi, Func<Task> jobsChanged) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || Briefing is not { } briefing || ReviewOpen || Mailbox?.CanMoveMail != true) return;
        var job = await jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "mail", "Prepare Inbox briefing cleanup",
            Kind: MailJobKinds.PrepareBriefingCleanup, ConnectionAlias: alias)
        {
            Input = new BriefingCleanupRequest(briefing.JobId, briefing.Revision, scope, deleteFyi)
        }, ct);
        ct.ThrowIfCancellationRequested();
        _previewId = job.Id;
        await LoadAsync(ct);
        ct.ThrowIfCancellationRequested();
        await jobsChanged();
    });

    public Task SelectAsync(string key, bool selected) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || Plan is not { } plan) return;
        var updated = await inputs.SelectAsync(alias, plan.Id, key, selected, ct);
        ct.ThrowIfCancellationRequested();
        Plan = updated;
        if (Plan is null) ReviewStatus = "The preview changed or expired. Open a new review.";
    });

    public Task SetUnsubscribeSelectedAsync(string key, bool selected) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || Plan is not { } plan) return;
        var updated = await inputs.SetUnsubscribeSelectedAsync(alias, plan.Id, key, selected, ct);
        ct.ThrowIfCancellationRequested();
        Plan = updated;
        if (Plan is null) ReviewStatus = "The preview changed or expired. Open a new review.";
    });

    public Task ApplyAsync(Func<Task> jobsChanged) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || Plan is not { Status: PaneCleanupStatus.Prepared, Included: > 0 } plan) return;
        var job = await jobs.QueueAsync(new($"apply:{plan.Id:N}", "mail", "Apply Inbox briefing cleanup",
            Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: alias, PreviewJobId: plan.Id, ConfirmationDigest: plan.Digest), ct);
        ct.ThrowIfCancellationRequested();
        CloseReview();
        Notice = $"Cleanup {job.StatusLabel.ToLowerInvariant()}. See Queue for progress.";
        await jobsChanged();
    });

    public void CloseReview()
    {
        _previewId = ReviewStatus = null;
        Plan = null;
    }

    public Task ToggleOriginalAsync(BriefingMessage message) => RunAsync(async ct =>
    {
        if (Alias is not { } alias || _originals.Remove(message.Id)) return;
        var original = await inputs.ReadOriginalAsync(alias, message, ct);
        ct.ThrowIfCancellationRequested();
        _originals[message.Id] = original;
    });

    private async Task LoadAsync(CancellationToken ct)
    {
        var mailboxes = await inputs.MailboxesAsync(ct);
        ct.ThrowIfCancellationRequested();
        Mailboxes = mailboxes;
        if (Mailbox is null)
        {
            ResetMailbox(mailboxes.FirstOrDefault()?.Alias);
        }
        var alias = Alias;
        var briefing = alias is null ? null : await inputs.ReadAsync(alias, ct);
        ct.ThrowIfCancellationRequested();
        var triage = alias is null ? null : await inputs.TriageStatusAsync(alias, ct);
        ct.ThrowIfCancellationRequested();
        if (briefing?.Revision != Briefing?.Revision)
        {
            CloseReview();
        }
        if (briefing?.JobId != Briefing?.JobId)
        {
            _originals.Clear();
        }
        Briefing = briefing;
        Triage = triage;
        if (_previewId is { } id && alias is not null)
        {
            var job = _workItems.FirstOrDefault(job => job.Id == id) ?? await jobs.GetByIdAsync(id, ct);
            ct.ThrowIfCancellationRequested();
            var plan = job?.Status == WorkItemStatus.Completed && Guid.TryParse(id, out var planId)
                ? await inputs.ReadPlanAsync(alias, planId, ct) : null;
            ct.ThrowIfCancellationRequested();
            Plan = plan;
            ReviewStatus = plan is { Status: not PaneCleanupStatus.Prepared }
                ? "The preview is no longer available. Open a new review." : job?.Message;
        }
        var refresh = _workItems.FirstOrDefault(job => job.Kind == (triage?.Enabled == true ? MailJobKinds.TriageInbox : MailJobKinds.DigestInboxBriefing)
            && job.ConnectionAlias == alias);
        RefreshStatus = triage?.Error ?? (refresh is not null && refresh.Status != WorkItemStatus.Completed ? refresh.Message : null);
        if (_loadFailed)
        {
            Notice = null;
            _loadFailed = false;
        }
    }

    private void ResetMailbox(string? alias)
    {
        Alias = alias;
        Briefing = null;
        Triage = null;
        RefreshStatus = null;
        _originals.Clear();
        CloseReview();
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, bool clearNotice = true)
    {
        if (_disposed || Busy || _owner is null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        var ct = operation.Token;
        if (clearNotice)
        {
            Notice = null;
            _loadFailed = false;
        }
        try
        {
            await action(ct);
            while (_reloadRequested && !ct.IsCancellationRequested)
            {
                _reloadRequested = false;
                await LoadAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex))
        {
            if (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Inbox briefing operation failed ({FailureType}).", ex.GetType().Name);
                Notice = "The briefing action could not be confirmed. Check Queue before trying again.";
                _loadFailed = !clearNotice;
            }
        }
        finally
        {
            if (_operation == operation)
            {
                _operation = null;
            }
        }
    }

    private void CancelOperation()
    {
        var operation = _operation;
        _operation = null;
        _reloadRequested = false;
        operation?.Cancel();
    }

    public void Dispose()
    {
        _disposed = true;
        CancelOperation();
    }
}
