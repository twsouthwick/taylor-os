using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Builds a cleanup preview from the synced Inbox copy. It reads only local state and never contacts the provider;
/// the owner reviews the saved plan in Mail and confirms it with a separate ApplyCleanupPlan job.
/// </summary>
internal sealed class BuildCleanupPreviewJobHandler(IConnectedAccountStore accounts, CleanupPlanStore plans)
    : IJobHandler<DashboardJobPayload>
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

        var (result, plan) = await plans.BuildAsync(execution.OwnerId, alias, execution.Id, grant.Revision, execution.Lease, ct);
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
/// partial run shows exactly what moved. It only archives or moves mail to Deleted Items or Trash.
/// </summary>
internal sealed class ApplyCleanupPlanJobHandler(
    IConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    CleanupPlanStore plans,
    IMailboxCleanupWriter writer,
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
                var mark = await plans.MarkAttemptingAsync(ownerId, start.PlanId, item.MessageId, execution.Lease, ct);
                if (mark == CleanupStartResult.ConnectionChanged)
                {
                    stop = "The account changed during cleanup. Prepare a new preview.";
                    break;
                }
                if (mark is CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost)
                {
                    throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
                }
                if (mark != CleanupStartResult.Started)
                {
                    continue;
                }

                var (outcome, reason, halt) = await MoveAsync(tokens!, client, start.Provider, item, ct);
                switch (outcome)
                {
                    case CleanupItemOutcome.Moved: moved++; break;
                    case CleanupItemOutcome.Skipped: skipped++; break;
                    case CleanupItemOutcome.Failed: failed++; break;
                    default: unknown++; break;
                }
                if (outcome != CleanupItemOutcome.Attempting)
                {
                    await plans.RecordOutcomeAsync(ownerId, start.PlanId, item.MessageId, outcome, reason, CancellationToken.None);
                }
                stop = halt;
                await execution.ReportAsync(execution.Checkpoint + 1, Math.Min(95, (index + 1) * 95 / items.Count),
                    $"Moved {moved} of {items.Count}.", new JobResult([], [], moved, failed + unknown), ct);
            }
            finished = true;
        }
        finally
        {
            await plans.FinishApplyAsync(ownerId, start.PlanId,
                finished ? stop ?? "Not attempted." : "Cleanup stopped before this message.", CancellationToken.None);
        }

        var view = await plans.GetLatestAsync(ownerId, alias, CancellationToken.None);
        var summaries = view?.Id == start.PlanId
            ? view.Groups.Where(g => !g.Excluded).Select(g => new TabSummary($"{execution.Id}-{g.Key}", g.Sender,
                $"{CleanupGrouping.DestinationLabel(g.DestinationId)}: {g.Moved} moved, {g.Skipped} skipped, {g.Failed} failed"
                + (g.Unknown > 0 ? $", {g.Unknown} unknown" : ""), null, payload.Source)).ToList()
            : [];
        var message = $"Moved {moved}, skipped {skipped}, failed {failed}" + (unknown > 0 ? $", {unknown} unknown" : "")
            + ". Nothing was sent or permanently deleted." + (stop is null ? "" : $" {stop}");
        return new JobOutcome(new JobResult(summaries, [], moved, failed + unknown), message);
    }

    // Returns the item's outcome, and a reason to stop the run when the rest can't safely continue. Attempting means unknown.
    private async Task<(CleanupItemOutcome Outcome, string? Reason, string? Halt)> MoveAsync(DelegatedAccessTokens tokens,
        HttpClient client, string provider, CleanupApplyItem item, CancellationToken ct)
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

        var result = await writer.MoveAsync(client, provider, token, item.MessageId, item.DestinationId, ct);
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
            result = await writer.MoveAsync(client, provider, token, item.MessageId, item.DestinationId, ct);
        }
        return result switch
        {
            CleanupWriteResult.Moved => (CleanupItemOutcome.Moved, null, null),
            CleanupWriteResult.NotFound => (CleanupItemOutcome.Skipped, "No longer in the mailbox.", null),
            CleanupWriteResult.Failed => (CleanupItemOutcome.Failed, "The provider rejected the move.", null),
            CleanupWriteResult.Throttled => (CleanupItemOutcome.Failed, "The provider asked Taylor OS to slow down.",
                "The provider asked Taylor OS to slow down. Prepare a new preview later."),
            CleanupWriteResult.ReconnectRequired => (CleanupItemOutcome.Failed, "The provider rejected the grant.", ReconnectHalt),
            _ => (CleanupItemOutcome.Attempting, null,
                "The provider didn't confirm a move. Check the mailbox before preparing a new preview.")
        };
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
