using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's cleanup previews for testing cleanup jobs' decisions, not the database fences behind them. It models the
/// store's refusals: the grant revision and move access, the job's lease, the plan's status and expiry, the owner's
/// unsubscribe approval and one start per approval, and per-message eligibility. Seed eligible mail with
/// <see cref="Suggest"/>, confirm a preview with <see cref="Confirm"/>, and change the grant, lease or a message mid-run to
/// simulate a reconnect, a lost lease or mail the owner handled. Sender keep rules and learned preferences aren't modelled.
/// </summary>
public sealed class InMemoryCleanupPlans(Guid grant, TimeProvider time) : ICleanupPlans, ICleanupPlanRuns
{
    /// <summary>How long a preview can be confirmed, as in the real store.</summary>
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);

    private readonly Dictionary<Guid, Plan> _plans = [];
    private readonly List<Candidate> _eligible = [];
    private readonly Dictionary<string, string> _ineligible = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>The connection's current grant revision; a reconnect changes it.</summary>
    public Guid Grant { get; set; } = grant;

    /// <summary>Whether the owner allowed moving mail for the connection.</summary>
    public bool CanMoveMail { get; set; } = true;

    /// <summary>When set, every lease check reports the lease as lost.</summary>
    public bool LeaseLost { get; set; }

    /// <summary>When set, every lease check reports that the owner cancelled the job.</summary>
    public bool CancelRequested { get; set; }

    /// <summary>Runs inside <see cref="AuthorizeUnsubscribeSendAsync"/> before it checks anything, to change state mid-run.</summary>
    public Action? BeforeAuthorizeSend { get; set; }

    /// <summary>Adds a message a preview may include, in the given group and destination.</summary>
    public void Suggest(string messageId, string groupKey, string destinationId, string sender = "news@example.test",
        string subject = "Newsletter", bool delete = false, string? sourceFolderId = null,
        MailCleanupCacheEffect cacheEffect = MailCleanupCacheEffect.RemoveSource)
    {
        lock (_gate)
            _eligible.Add(new(messageId, groupKey, destinationId, sender, subject, delete, sourceFolderId, cacheEffect));
    }

    /// <summary>Makes a message no longer eligible, as when the owner handles it during a run.</summary>
    public void MakeIneligible(string messageId, string reason = "The owner handled this message.")
    {
        lock (_gate)
            _ineligible[messageId] = reason;
    }

    /// <summary>Confirms a prepared, unexpired preview for <paramref name="applyJobId"/>, as queue admission does.</summary>
    public void Confirm(Guid planId, Guid applyJobId)
    {
        lock (_gate)
        {
            var plan = _plans[planId];
            if (plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= time.GetUtcNow() || plan.Grant != Grant || !CanMoveMail)
                throw new InvalidOperationException("This preview can't be confirmed.");
            plan.Status = CleanupPlanStatus.Confirmed;
            plan.ApplyJobId = applyJobId;
        }
    }

    /// <summary>The endpoint each group's newest deleted message offers, once a check saved it.</summary>
    public Uri? Endpoint(Guid planId, string groupKey)
    {
        lock (_gate)
            return _plans[planId].Items.FirstOrDefault(i => i.GroupKey == groupKey && i.Endpoint is not null)?.Endpoint;
    }

    public Task<(CleanupBuildResult Result, CleanupPlanView? Plan)> BuildAsync(string alias, Guid planId, Guid grantRevision,
        CleanupLease lease, SemanticCleanupOptions? semantic, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (BeginPlan(alias, planId, grantRevision) is { } stop)
                return Task.FromResult<(CleanupBuildResult, CleanupPlanView?)>((stop, stop == CleanupBuildResult.Saved ? View(_plans[planId]) : null));
            var plan = NewPlan(alias, planId, grantRevision, CleanupPlanSource.Suggestions);
            plan.Items.AddRange(_eligible.Where(c => !_ineligible.ContainsKey(c.MessageId)).Select(c => new Item(c)));
            return Task.FromResult<(CleanupBuildResult, CleanupPlanView?)>((CleanupBuildResult.Saved, View(plan)));
        }
    }

    public Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SaveProposalAsync(string alias, Guid planId,
        Guid grantRevision, CleanupLease lease, IReadOnlyList<CleanupProposalGroup> groups, SemanticCleanupOptions? semantic,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (BeginPlan(alias, planId, grantRevision) is { } stop)
                return Task.FromResult<(CleanupBuildResult, CleanupPlanView?, int)>(
                    (stop, stop == CleanupBuildResult.Saved ? View(_plans[planId]) : null, 0));
            var plan = NewPlan(alias, planId, grantRevision, CleanupPlanSource.Agent);
            var eligible = _eligible.Where(c => !_ineligible.ContainsKey(c.MessageId)).ToDictionary(c => c.MessageId, StringComparer.Ordinal);
            var dropped = 0;
            foreach (var group in groups)
            {
                foreach (var id in group.MessageIds)
                {
                    if (!eligible.Remove(id, out var candidate))
                    {
                        dropped++;
                        continue;
                    }
                    var delete = group.Action == MailSuggestion.Delete;
                    plan.Items.Add(new(candidate with
                    {
                        GroupKey = $"{candidate.Sender}|{group.Action}", DestinationId = delete ? "trash" : "archive", Delete = delete
                    }) { MatchReason = group.Reason });
                }
            }
            return Task.FromResult<(CleanupBuildResult, CleanupPlanView?, int)>((CleanupBuildResult.Saved, View(plan), dropped));
        }
    }

    public Task<CleanupApplyStart> BeginApplyAsync(Guid applyJobId, CleanupLease lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (LeaseState() is { } leaseStop)
                return Task.FromResult(new CleanupApplyStart(leaseStop));
            var plan = _plans.Values.SingleOrDefault(p => p.ApplyJobId == applyJobId);
            if (plan is null || plan.Status != CleanupPlanStatus.Confirmed)
                return Task.FromResult(new CleanupApplyStart(CleanupStartResult.NotConfirmed));
            if (!IsGrantCurrent(plan))
            {
                plan.Status = CleanupPlanStatus.Expired;
                return Task.FromResult(new CleanupApplyStart(CleanupStartResult.ConnectionChanged, plan.Id));
            }
            plan.Status = CleanupPlanStatus.Applying;
            List<CleanupApplyItem> items = [];
            var skipped = 0;
            foreach (var item in plan.Items.Where(i => !i.Excluded))
            {
                if (_ineligible.TryGetValue(item.MessageId, out var reason))
                {
                    item.Outcome = CleanupItemOutcome.Skipped;
                    item.Reason = reason;
                    if (item.UnsubscribeSelected)
                        item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
                    skipped++;
                    continue;
                }
                items.Add(new(item.MessageId, item.DestinationId, item.GroupKey, item.UnsubscribeSelected, item.SourceFolderId,
                    item.CacheEffect));
            }
            return Task.FromResult(new CleanupApplyStart(CleanupStartResult.Started, plan.Id, "fake", plan.Grant, items, skipped));
        }
    }

    public Task<CleanupStartResult> MarkAttemptingAsync(Guid planId, string messageId, CleanupLease lease, bool retry,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Applying(planId, lease) is { } stop)
                return Task.FromResult(stop);
            var expected = retry ? CleanupItemOutcome.Attempting : (CleanupItemOutcome?)null;
            var item = _plans[planId].Items.SingleOrDefault(i => i.MessageId == messageId && !i.Excluded && i.Outcome == expected);
            if (item is null)
                return Task.FromResult(CleanupStartResult.NotConfirmed);
            if (_ineligible.TryGetValue(messageId, out var reason))
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.Reason = reason;
                return Task.FromResult(CleanupStartResult.Skipped);
            }
            item.Outcome = CleanupItemOutcome.Attempting;
            return Task.FromResult(CleanupStartResult.Started);
        }
    }

    public Task RecordOutcomeAsync(Guid planId, CleanupApplyItem item, CleanupItemOutcome outcome, string? reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var saved = _plans[planId].Items.Single(i => i.MessageId == item.MessageId);
            if (saved.Outcome is null or CleanupItemOutcome.Attempting)
                (saved.Outcome, saved.Reason) = (outcome, reason);
        }
        return Task.CompletedTask;
    }

    public Task<CleanupPlanView?> FinishApplyAsync(Guid planId, string notAttemptedReason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_plans.TryGetValue(planId, out var plan))
                return Task.FromResult<CleanupPlanView?>(null);
            if (plan.Status == CleanupPlanStatus.Applying)
            {
                plan.Status = CleanupPlanStatus.Applied;
                foreach (var item in plan.Items.Where(i => !i.Excluded))
                {
                    if (item.Outcome is null)
                        (item.Outcome, item.Reason) = (CleanupItemOutcome.Skipped, notAttemptedReason);
                    if (item.UnsubscribeSelected && item.UnsubscribeOutcome is null)
                        item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
                }
            }
            return Task.FromResult<CleanupPlanView?>(View(plan));
        }
    }

    public Task<(CleanupStartResult Result, Uri? Endpoint)> BeginUnsubscribeAsync(Guid planId, string messageId, CleanupLease lease,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Applying(planId, lease) is { } stop)
                return Task.FromResult<(CleanupStartResult, Uri?)>((stop, null));
            var plan = _plans[planId];
            var item = plan.Items.SingleOrDefault(i => i.MessageId == messageId && !i.Excluded && i.Outcome is null
                && i.UnsubscribeSelected && i.UnsubscribeOutcome is null);
            if (item is null)
                return Task.FromResult<(CleanupStartResult, Uri?)>((CleanupStartResult.NotConfirmed, null));
            var endpoint = !_ineligible.ContainsKey(messageId) && plan.ExpiresAtUtc > time.GetUtcNow()
                && item.UnsubscribeStatus == OneClickUnsubscribeStatus.Available ? item.Endpoint : null;
            item.UnsubscribeOutcome = endpoint is null ? CleanupUnsubscribeOutcome.Skipped : CleanupUnsubscribeOutcome.Attempting;
            return Task.FromResult<(CleanupStartResult, Uri?)>(
                (endpoint is null ? CleanupStartResult.Skipped : CleanupStartResult.Started, endpoint));
        }
    }

    public Task<(CleanupStartResult Result, Uri? Endpoint)> AuthorizeUnsubscribeSendAsync(Guid planId, string messageId,
        CleanupLease lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeAuthorizeSend?.Invoke();
        lock (_gate)
        {
            if (Applying(planId, lease) is { } stop)
                return Task.FromResult<(CleanupStartResult, Uri?)>((stop, null));
            var plan = _plans[planId];
            var item = plan.Items.SingleOrDefault(i => i.MessageId == messageId && !i.Excluded && i.Outcome is null
                && i.UnsubscribeSelected && i.UnsubscribeStatus == OneClickUnsubscribeStatus.Available
                && i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting);
            return Task.FromResult<(CleanupStartResult, Uri?)>(
                item is null || plan.ExpiresAtUtc <= time.GetUtcNow() || _ineligible.ContainsKey(messageId)
                    ? (CleanupStartResult.Skipped, null)
                    : (CleanupStartResult.Started, item.Endpoint));
        }
    }

    public Task RecordUnsubscribeOutcomeAsync(Guid planId, string messageId, CleanupUnsubscribeOutcome outcome, CancellationToken ct)
    {
        lock (_gate)
        {
            var item = _plans[planId].Items.Single(i => i.MessageId == messageId);
            if (item.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting)
                item.UnsubscribeOutcome = outcome;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OneClickUnsubscribeCandidate>> UnsubscribeCandidatesAsync(Guid planId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<OneClickUnsubscribeCandidate>>(_plans[planId].Items
                .Where(i => i.Delete).GroupBy(i => i.GroupKey, StringComparer.Ordinal)
                .Where(g => g.All(i => i.UnsubscribeStatus is null))
                .Select(g => new OneClickUnsubscribeCandidate(g.Key, g.First().MessageId, time.GetUtcNow()))
                .ToList());
    }

    public Task EnsureUnsubscribeCheckCurrentAsync(string alias, Guid grantRevision, CleanupLease lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (grantRevision != Grant || !CanMoveMail)
                throw new UnsubscribeCheckStoppedException();
            if (LeaseState() is not null)
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
        }
        return Task.CompletedTask;
    }

    public Task<CleanupPlanView?> SaveUnsubscribeChecksAsync(Guid planId, CleanupLease lease,
        IReadOnlyList<(OneClickUnsubscribeCandidate Candidate, OneClickUnsubscribeResult Result)> checks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (LeaseState() is not null)
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
            var plan = _plans[planId];
            if (plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= time.GetUtcNow() || !IsGrantCurrent(plan))
                return Task.FromResult<CleanupPlanView?>(null);
            foreach (var (candidate, result) in checks)
            {
                var item = plan.Items.Single(i => i.MessageId == candidate.MessageId);
                item.UnsubscribeStatus = result.Status;
                if (result is { Status: OneClickUnsubscribeStatus.Available, Endpoint: { } endpoint, SigningDomain: { } domain })
                    (item.Endpoint, item.UnsubscribeDomain) = (endpoint, domain);
            }
            return Task.FromResult<CleanupPlanView?>(View(plan));
        }
    }

    public Task<CleanupPlanView?> GetLatestAsync(string alias, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_plans.Values.Where(p => p.Alias == alias).OrderByDescending(p => p.Sequence)
                .Select(View).FirstOrDefault());
    }

    public Task<CleanupPlanView?> GetAsync(Guid planId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_plans.TryGetValue(planId, out var plan) ? View(plan) : null);
    }

    public Task<CleanupPlanView?> SetBriefingGroupSelectedAsync(string alias, Guid planId, string groupKey, bool selected,
        CancellationToken ct) => Task.FromResult<CleanupPlanView?>(null);

    public Task<CleanupPlanView?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected,
        CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_plans.TryGetValue(planId, out var plan) || plan.Alias != alias || !IsEditable(plan))
                return Task.FromResult<CleanupPlanView?>(null);
            var item = plan.Items.SingleOrDefault(i => i.GroupKey == groupKey && !i.Excluded
                && i.UnsubscribeStatus == OneClickUnsubscribeStatus.Available && i.Endpoint is not null);
            if (item is null)
                return Task.FromResult<CleanupPlanView?>(null);
            item.UnsubscribeSelected = selected;
            return Task.FromResult<CleanupPlanView?>(View(plan));
        }
    }

    public Task<CleanupPlanView?> ExcludeGroupAsync(Guid planId, string groupKey, bool keepSender, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_plans.TryGetValue(planId, out var plan) || !IsEditable(plan))
                return Task.FromResult<CleanupPlanView?>(null);
            foreach (var item in plan.Items.Where(i => i.GroupKey == groupKey))
                (item.Excluded, item.UnsubscribeSelected) = (true, false);
            return Task.FromResult<CleanupPlanView?>(View(plan));
        }
    }

    public Task<bool> KeepSenderAsync(string alias, string messageId, CancellationToken ct) => Task.FromResult(false);

    public Task<IReadOnlyList<SenderPreferenceView>> ListPreferencesAsync(string alias, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SenderPreferenceView>>([]);

    public Task<bool> ForgetSenderAsync(string alias, string senderKey, CancellationToken ct) => Task.FromResult(false);

    public Task<int> ResetPreferencesAsync(string alias, CancellationToken ct) => Task.FromResult(0);

    private CleanupBuildResult? BeginPlan(string alias, Guid planId, Guid grantRevision)
    {
        if (grantRevision != Grant)
            return CleanupBuildResult.ConnectionChanged;
        if (!CanMoveMail)
            return CleanupBuildResult.CleanupNotEnabled;
        if (LeaseState() is { } lease)
            return lease == CleanupStartResult.LeaseLost ? CleanupBuildResult.LeaseLost : CleanupBuildResult.CancelRequested;
        if (_plans.ContainsKey(planId))
            return CleanupBuildResult.Saved;
        foreach (var older in _plans.Values.Where(p => p.Alias == alias && p.Status == CleanupPlanStatus.Prepared))
            older.Status = CleanupPlanStatus.Expired;
        return null;
    }

    private Plan NewPlan(string alias, Guid planId, Guid grantRevision, CleanupPlanSource source)
    {
        var now = time.GetUtcNow();
        var plan = new Plan(planId, alias, grantRevision, source, now, now + PreviewLifetime, _plans.Count);
        _plans[planId] = plan;
        return plan;
    }

    private CleanupStartResult? Applying(Guid planId, CleanupLease lease)
    {
        if (!_plans.TryGetValue(planId, out var plan) || plan.ApplyJobId != lease.JobId || plan.Status != CleanupPlanStatus.Applying)
            return CleanupStartResult.NotConfirmed;
        if (!IsGrantCurrent(plan))
            return CleanupStartResult.ConnectionChanged;
        return LeaseState();
    }

    private CleanupStartResult? LeaseState() =>
        LeaseLost ? CleanupStartResult.LeaseLost : CancelRequested ? CleanupStartResult.CancelRequested : null;

    private bool IsGrantCurrent(Plan plan) => plan.Grant == Grant && CanMoveMail;

    private bool IsEditable(Plan plan) => plan.Status == CleanupPlanStatus.Prepared && plan.ExpiresAtUtc > time.GetUtcNow();

    private CleanupPlanView View(Plan plan)
    {
        var status = plan.Status == CleanupPlanStatus.Prepared && plan.ExpiresAtUtc <= time.GetUtcNow()
            ? CleanupPlanStatus.Expired : plan.Status;
        var groups = plan.Items.GroupBy(i => i.GroupKey, StringComparer.Ordinal).Select(g =>
        {
            var shown = g.Any(i => !i.Excluded) ? g.Where(i => !i.Excluded).ToList() : g.ToList();
            var first = shown[0];
            var unsubscribe = g.FirstOrDefault(i => !i.Excluded && i.UnsubscribeStatus is not null) is { } carrier
                ? new CleanupUnsubscribeView(carrier.UnsubscribeStatus!.Value,
                    carrier.UnsubscribeStatus == OneClickUnsubscribeStatus.Available ? carrier.UnsubscribeDomain : null,
                    carrier.UnsubscribeSelected, carrier.UnsubscribeOutcome)
                : null;
            return new CleanupGroupView(g.Key, first.Sender, first.Subject, first.DestinationId, shown.Count, g.All(i => i.Excluded),
                g.Count(i => i.Outcome == CleanupItemOutcome.Moved), g.Count(i => i.Outcome == CleanupItemOutcome.Skipped),
                g.Count(i => i.Outcome == CleanupItemOutcome.Failed), g.Count(i => i.Outcome == CleanupItemOutcome.Attempting),
                first.MatchReason)
            {
                DestinationLabel = first.DestinationId == "trash" ? "Trash" : "Archive",
                Unsubscribe = unsubscribe
            };
        }).ToList();
        return new CleanupPlanView(plan.Id, plan.Alias, status, plan.CreatedAtUtc, plan.ExpiresAtUtc,
            $"{plan.Id:N}-{plan.Items.Count(i => !i.Excluded)}-{plan.Items.Count(i => i.UnsubscribeSelected)}", 0, groups)
        {
            Source = plan.Source
        };
    }

    private sealed record Candidate(string MessageId, string GroupKey, string DestinationId, string Sender, string Subject,
        bool Delete, string? SourceFolderId, MailCleanupCacheEffect CacheEffect);

    private sealed class Plan(Guid id, string alias, Guid grant, CleanupPlanSource source, DateTimeOffset created,
        DateTimeOffset expires, int sequence)
    {
        public Guid Id => id;
        public string Alias => alias;
        public Guid Grant => grant;
        public CleanupPlanSource Source => source;
        public DateTimeOffset CreatedAtUtc => created;
        public DateTimeOffset ExpiresAtUtc => expires;
        public int Sequence => sequence;
        public CleanupPlanStatus Status { get; set; } = CleanupPlanStatus.Prepared;
        public Guid? ApplyJobId { get; set; }
        public List<Item> Items { get; } = [];
    }

    private sealed class Item(Candidate candidate)
    {
        public string MessageId => candidate.MessageId;
        public string GroupKey => candidate.GroupKey;
        public string DestinationId => candidate.DestinationId;
        public string Sender => candidate.Sender;
        public string Subject => candidate.Subject;
        public bool Delete => candidate.Delete;
        public string? SourceFolderId => candidate.SourceFolderId;
        public MailCleanupCacheEffect CacheEffect => candidate.CacheEffect;
        public bool Excluded { get; set; }
        public CleanupItemOutcome? Outcome { get; set; }
        public string? Reason { get; set; }
        public string MatchReason { get; init; } = "";
        public OneClickUnsubscribeStatus? UnsubscribeStatus { get; set; }
        public Uri? Endpoint { get; set; }
        public string? UnsubscribeDomain { get; set; }
        public bool UnsubscribeSelected { get; set; }
        public CleanupUnsubscribeOutcome? UnsubscribeOutcome { get; set; }
    }
}
