using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Builds a cleanup preview from the synced Inbox copy. It reads only local state and never contacts the provider;
/// the owner reviews the saved plan in Mail and confirms it with a separate ApplyCleanupPlan job. When the semantic
/// index is configured, the preview also groups and protects mail by meaning using vectors already saved for the
/// Inbox; it never calls the embedding service itself.
/// </summary>
internal sealed class BuildCleanupPreviewJobHandler(IConnectedAccountStore accounts, CleanupPlanStore plans,
    EmbeddingSettings? embeddings = null) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("A cleanup preview requires a connection.");
        var grant = await accounts.GetGrantAsync(execution.OwnerId, alias, ct)
            ?? throw new JobReconnectException("Reconnect the account in Accounts before preparing cleanup.");
        if (!grant.CleanupEnabled)
        {
            throw new JobFailedException("cleanup_not_enabled", "Enable cleanup for this account in Accounts before preparing a preview.");
        }

        var (result, plan) = await plans.BuildAsync(execution.OwnerId, alias, execution.Id, grant.Revision, execution.Lease, ct,
            embeddings?.Cleanup);
        switch (result)
        {
            case CleanupBuildResult.ConnectionChanged:
                throw new TransientJobException("The account was reconnected while the preview was prepared.", "connection_changed");
            case CleanupBuildResult.CleanupNotEnabled:
                throw new JobFailedException("cleanup_not_enabled", "Enable cleanup for this account in Accounts before preparing a preview.");
            case CleanupBuildResult.CancelRequested or CleanupBuildResult.LeaseLost:
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
        }

        var groups = plan!.Groups.GroupBy(g => g.DestinationId)
            .Select(g => $"{g.Sum(x => x.Count)} × {CleanupGrouping.DestinationLabel(g.Key).ToLowerInvariant()}");
        var detail = plan.Included == 0
            ? "Nothing to clean up. Needs you, handled and kept mail is never included."
            : $"{plan.Included} messages in {plan.Groups.Count} groups: {string.Join(", ", groups)}."
                + (plan.Omitted > 0 ? $" {plan.Omitted} more wait for the next preview." : "");
        return new JobOutcome(new JobResult([new TabSummary($"{execution.Id}-preview", payload.Title, detail, null, payload.Source)], [], 1, 0),
            "Preview ready. Review and confirm it in Mail before it expires; nothing was changed.");
    }
}

/// <summary>
/// Applies the one plan its job confirmed. Each message is revalidated, attempted at most once and recorded, so a
/// partial run shows what moved and which explicitly approved one-click requests succeeded.
/// </summary>
internal sealed class ApplyCleanupPlanJobHandler(
    IConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    CleanupPlanStore plans,
    IMailboxCleanupWriter writer,
    IUnsubscribeSender unsubscribe,
    IHttpClientFactory http,
    IDelegatedTokenRefresher tokenRefresher,
    TimeProvider time,
    ILogger<ApplyCleanupPlanJobHandler> logger) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var ownerId = execution.OwnerId;
        var alias = execution.ConnectionAlias ?? throw new InvalidOperationException("Cleanup requires a connection.");
        var start = await plans.BeginApplyAsync(ownerId, execution.Id, execution.Lease, ct);
        switch (start.Result)
        {
            case CleanupStartResult.NotConfirmed:
                throw new JobFailedException("not_confirmed", "This cleanup wasn't confirmed or already ran. Prepare a new preview.");
            case CleanupStartResult.ConnectionChanged:
                throw new JobFailedException("connection_changed", "The account changed after you confirmed. Nothing was moved; prepare a new preview.");
            case CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost:
                throw new OperationCanceledException("The cleanup was cancelled before it started.");
        }

        var items = start.Items!;
        int moved = 0, skipped = start.Skipped, failed = 0, unknown = 0;
        string? stop = null;
        var finished = false;
        try
        {
            var grant = await accounts.GetGrantAsync(ownerId, alias, ct);
            if (grant is null || grant.Revision != start.GrantRevision || !grant.CleanupEnabled)
            {
                stop = "The account changed after you confirmed. Prepare a new preview.";
            }
            var client = http.CreateClient(SyncInboxJobHandler.HttpClientName);
            var tokens = grant is null ? null
                : new DelegatedAccessTokens(accounts, settings, tokenRefresher, time, logger, ownerId, grant, client);

            for (var index = 0; index < items.Count && stop is null; index++)
            {
                var item = items[index];
                if (item.UnsubscribeSelected)
                {
                    var completed = index;
                    stop = await UnsubscribeAsync(start, item, execution.Lease, receipt => ReportAsync(completed, receipt), ct);
                    if (stop is not null) break;
                }
                var (outcome, reason, halt) = await MoveAsync(tokens!, client, start, item, execution.Lease, ct);
                if (outcome is null)
                {
                    stop = halt;
                    continue;
                }
                switch (outcome)
                {
                    case CleanupItemOutcome.Moved: moved++; break;
                    case CleanupItemOutcome.Skipped: skipped++; break;
                    case CleanupItemOutcome.Failed: failed++; break;
                    default: unknown++; break;
                }
                if (outcome is not (CleanupItemOutcome.Attempting or CleanupItemOutcome.Skipped) || reason is not null)
                {
                    await plans.RecordOutcomeAsync(ownerId, start.PlanId, item.MessageId, outcome.Value, reason, CancellationToken.None);
                }
                stop = halt;
                await ReportAsync(index + 1);
            }
            finished = true;
        }
        finally
        {
            await plans.FinishApplyAsync(ownerId, start.PlanId,
                finished ? stop ?? "Not attempted." : "Cleanup stopped before this message.", CancellationToken.None);
        }

        // Totals come from the finished plan, which also records what an early stop left untouched.
        var view = await plans.GetAsync(ownerId, start.PlanId, CancellationToken.None);
        var included = view?.Groups.Where(g => !g.Excluded).ToList() ?? [];
        moved = included.Sum(g => g.Moved);
        skipped = included.Sum(g => g.Skipped);
        failed = included.Sum(g => g.Failed);
        unknown = included.Sum(g => g.Unknown);
        var counts = $"Moved {moved}, skipped {skipped}, failed {failed}" + (unknown > 0 ? $", {unknown} unknown" : "") + "."
            + (included.Any(g => g.Unsubscribe is { Selected: > 0 })
                ? $" Unsubscribe: {included.Sum(g => g.Unsubscribe?.Succeeded ?? 0)} succeeded of {included.Sum(g => g.Unsubscribe?.Selected ?? 0)} approved."
                : "");
        var message = stop is null
            ? $"{counts} No email was sent or permanently deleted."
            : $"Cleanup stopped early: {stop} {counts} No email was sent or permanently deleted.";
        // An early stop is an interruption, so the job never reads as a complete apply.
        var failedSteps = failed + unknown + UnsubscribeFailures(included) + (stop is null ? 0 : 1);
        return new JobOutcome(new JobResult(Summaries(execution, payload, view), [],
            moved + included.Sum(g => g.Unsubscribe?.Succeeded ?? 0), failedSteps), message);

        async Task ReportAsync(int complete, bool receipt = false)
        {
            var latest = await plans.GetAsync(ownerId, start.PlanId, receipt ? CancellationToken.None : ct);
            var groups = latest?.Groups ?? [];
            var result = new JobResult(Summaries(execution, payload, latest), [], moved + groups.Sum(g => g.Unsubscribe?.Succeeded ?? 0),
                failed + unknown + UnsubscribeFailures(groups));
            var progress = complete * 95 / items.Count;
            var message = $"Moved {moved} of {items.Count}.";
            if (receipt)
            {
                await execution.ReportProviderReceiptAsync(execution.Checkpoint + 1, progress, message, result);
            }
            else
            {
                await execution.ReportAsync(execution.Checkpoint + 1, progress, message, result, ct);
            }
        }
    }

    private static int UnsubscribeFailures(IEnumerable<CleanupGroupView> groups) =>
        groups.Sum(g => g.Unsubscribe is { } action ? action.Blocked + action.Failed + action.Unknown : 0);

    private static List<TabSummary> Summaries(JobExecution execution, DashboardJobPayload payload, CleanupPlanView? plan) =>
        plan?.Groups.Where(g => !g.Excluded).Select(g =>
        {
            var move = $"{CleanupGrouping.DestinationLabel(g.DestinationId)}: {g.Moved} moved, {g.Skipped} skipped, {g.Failed} failed"
                + (g.Unknown > 0 ? $", {g.Unknown} unknown" : "");
            var id = $"{execution.Id}-{g.Key}";
            return g.Unsubscribe is { Selected: > 0 } action
                ? new TabSummary(id, "One-click unsubscribe",
                    $"Unsubscribe: {action.Succeeded} succeeded, {action.Skipped} skipped, {action.Blocked} blocked, "
                    + $"{action.Failed} failed, {action.Unknown} unknown. {move}.", null, payload.Source)
                : new TabSummary(id, g.Sender,
                    $"{(string.IsNullOrEmpty(g.Sender) ? "(unknown sender)" : g.Sender)} · {(string.IsNullOrEmpty(g.Subject) ? "(no subject)" : g.Subject)} → {move}",
                    null, payload.Source);
        }).ToList() ?? [];

    private async Task<string?> UnsubscribeAsync(CleanupApplyStart start, CleanupApplyItem item, JobLease lease,
        Func<bool, Task> report, CancellationToken ct)
    {
        var (result, endpoint) = await plans.BeginUnsubscribeAsync(lease.OwnerId, start.PlanId, item.MessageId, lease, ct);
        switch (result)
        {
            case CleanupStartResult.Started when endpoint is not null:
                var dispatched = false;
                try
                {
                    // Save an unconfirmed receipt before the POST, so even a lost worker leaves an Activity record.
                    await report(false);
                    ct.ThrowIfCancellationRequested();
                    if (time.GetUtcNow() >= start.ExpiresAtUtc) return null;
                    dispatched = true;
                    var outcome = await unsubscribe.SendAsync(endpoint, ct);
                    await plans.RecordUnsubscribeOutcomeAsync(lease.OwnerId, start.PlanId, item.MessageId, outcome, CancellationToken.None);
                }
                finally
                {
                    if (!dispatched)
                    {
                        await plans.RecordUnsubscribeOutcomeAsync(lease.OwnerId, start.PlanId, item.MessageId,
                            CleanupUnsubscribeOutcome.Skipped, CancellationToken.None);
                    }
                    await report(true);
                }
                return null;
            case CleanupStartResult.Skipped:
                return null;
            case CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost:
                throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
            case CleanupStartResult.ConnectionChanged:
                return "The account changed during cleanup. Prepare a new preview.";
            default:
                return "Unsubscribe was no longer authorized by this preview. Prepare a new preview.";
        }
    }

    // Returns the item's outcome (null when it was no longer attemptable), and a reason to stop the run when the rest can't
    // safely continue. Attempting means unknown. Each POST is authorized right before it is sent: after any token renewal,
    // the grant, lease and message are rechecked, so a reconnect or owner change during renewal stops the write.
    private async Task<(CleanupItemOutcome? Outcome, string? Reason, string? Halt)> MoveAsync(DelegatedAccessTokens tokens,
        HttpClient client, CleanupApplyStart start, CleanupApplyItem item, JobLease lease, CancellationToken ct)
    {
        string token;
        try
        {
            token = await tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException)
        {
            return RenewalFailed(ex);
        }
        if (await AuthorizeAsync(start, item, lease, retry: false, ct) is { } denied)
        {
            return denied;
        }

        var result = await writer.MoveAsync(client, start.Provider, token, item.MessageId, item.DestinationId, ct);
        if (result == CleanupWriteResult.ReconnectRequired && tokens.CanRetryRejected)
        {
            // A rejected token made no change, so one retry with a refreshed token is safe.
            try
            {
                token = await tokens.RefreshAsync(ct);
            }
            catch (Exception ex) when (ex is EmailProviderException or HttpRequestException)
            {
                return RenewalFailed(ex);
            }
            if (await AuthorizeAsync(start, item, lease, retry: true, ct) is { } deniedRetry)
            {
                return deniedRetry;
            }
            result = await writer.MoveAsync(client, start.Provider, token, item.MessageId, item.DestinationId, ct);
        }
        return result switch
        {
            CleanupWriteResult.Moved => (CleanupItemOutcome.Moved, null, null),
            CleanupWriteResult.NotFound or CleanupWriteResult.NotInInbox => (CleanupItemOutcome.Skipped, "No longer in the mailbox's Inbox.", null),
            CleanupWriteResult.Failed => (CleanupItemOutcome.Failed, "The provider rejected the move.", null),
            CleanupWriteResult.Throttled => (CleanupItemOutcome.Failed, "The provider asked Taylor OS to slow down.",
                "The provider asked Taylor OS to slow down. Prepare a new preview later."),
            CleanupWriteResult.ReconnectRequired => (CleanupItemOutcome.Failed, "The provider rejected the grant.", ReconnectHalt),
            _ => (CleanupItemOutcome.Attempting, null,
                "The provider didn't confirm a move. Check the mailbox before preparing a new preview.")
        };
    }

    // Null when the write may proceed. A skipped item is already recorded by the store.
    private async Task<(CleanupItemOutcome?, string?, string?)?> AuthorizeAsync(CleanupApplyStart start, CleanupApplyItem item,
        JobLease lease, bool retry, CancellationToken ct)
    {
        switch (await plans.MarkAttemptingAsync(lease.OwnerId, start.PlanId, item.MessageId, lease, ct, retry))
        {
            case CleanupStartResult.Started:
                return null;
            case CleanupStartResult.Skipped:
                return (CleanupItemOutcome.Skipped, null, null);
            case CleanupStartResult.ConnectionChanged:
                return (retry ? CleanupItemOutcome.Failed : null, retry ? "The account changed during cleanup." : null,
                    "The account changed during cleanup. Prepare a new preview.");
            case CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost:
                throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
            default:
                return (null, null, null);
        }
    }

    private const string ReconnectHalt = "Reconnect the account and enable cleanup again in Accounts.";

    // Renewing the token failed before any write was sent for this message.
    private (CleanupItemOutcome, string?, string?) RenewalFailed(Exception ex)
    {
        logger.LogWarning("Cleanup could not renew its access token: {ExceptionType}.", ex.GetType().Name);
        return ex is EmailProviderException { Failure: EmailProviderFailure.ReconnectRequired }
            ? (CleanupItemOutcome.Failed, "The provider rejected the grant.", ReconnectHalt)
            : (CleanupItemOutcome.Failed, "Taylor OS couldn't renew access.", "The provider was unavailable. Prepare a new preview later.");
    }
}
