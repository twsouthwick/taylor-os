
namespace TayOs.Mail;

/// <summary>
/// Builds a cleanup preview from the synced Inbox copy; the owner reviews the saved plan in Mail and confirms it with a
/// separate ApplyCleanupPlan job. Its only provider requests are read-only raw reads of unsubscribe candidates, the newest
/// deleted message of each group, to verify one-click unsubscribe. When the semantic index is configured, the preview
/// also groups and protects mail by meaning using vectors already saved for the Inbox; it never calls the embedding
/// service itself.
/// </summary>
internal sealed class BuildCleanupPreviewJobHandler(MailEmbeddings embeddings) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var mail = UserMail.Of(context.User);
        var (accounts, plans, unsubscribe) = (mail.Accounts, mail.CleanupRuns, mail.UnsubscribeChecks);
        var lease = context.Job.Lease.ForCleanup();
        var alias = context.Job.ConnectionAlias ?? throw new InvalidOperationException("A cleanup preview requires a connection.");
        var grant = await accounts.GetGrantAsync(alias, ct)
            ?? throw new JobReconnectException("Reconnect the account in Accounts before preparing cleanup.");
        if (!grant.CanMoveMail)
        {
            throw new JobFailedException("cleanup_not_enabled", "Add move mail access for this account in Accounts before preparing a preview.");
        }

        var semantic = embeddings.Settings?.Cleanup;
        var (result, candidates) = await plans.ReadCandidatesAsync(alias, grant.Revision, semantic, CleanupPlanner.MaxItems, ct);
        CleanupPlanView? plan = null;
        if (candidates is not null)
        {
            (result, plan, _) = await plans.SavePlanAsync(alias, context.Job.Id, grant.Revision, lease,
                CleanupPlanner.Preview(candidates, semantic), semantic, ct);
        }
        switch (result)
        {
            case CleanupBuildResult.ConnectionChanged:
                throw new TransientJobException("The account was reconnected while the preview was prepared.", "connection_changed");
            case CleanupBuildResult.CleanupNotEnabled:
                throw new JobFailedException("cleanup_not_enabled", "Add move mail access for this account in Accounts before preparing a preview.");
            case CleanupBuildResult.CancelRequested or CleanupBuildResult.LeaseLost:
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
        }

        plan = await unsubscribe.RunAsync(alias, grant.Revision, plan!, lease, ct);
        var groups = plan.Groups.GroupBy(g => g.DestinationId)
            .Select(g => $"{g.Sum(x => x.Count)} × {g.First().DestinationLabel.ToLowerInvariant()}");
        var detail = plan.Included == 0
            ? "Nothing to clean up. Needs you, handled and kept mail is never included."
            : $"{plan.Included} messages in {plan.Groups.Count} groups: {string.Join(", ", groups)}."
                + (plan.Omitted > 0 ? $" {plan.Omitted} more wait for the next preview." : "");
        return new JobOutcome(new JobResult([new TabSummary($"{context.Job.Id}-preview", payload.Title, detail, null, payload.Source)], [], 1, 0),
            "Preview ready. Review and confirm it in Mail before it expires; nothing was changed.");
    }
}

/// <summary>
/// Applies the one plan its job confirmed. Each message is revalidated, attempted at most once and recorded, so a
/// partial run shows exactly what moved. It only archives or moves mail to Deleted Items or Trash, and sends the
/// one-click unsubscribe requests the owner approved in the preview, each at most once.
/// </summary>
internal sealed class ApplyCleanupPlanJobHandler(
    IOneClickUnsubscribeSender unsubscribe,
    IOwnerChangePublisher changes,
    ILogger<ApplyCleanupPlanJobHandler> logger) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var ownerId = context.User.Id;
        var mail = UserMail.Of(context.User);
        var (accounts, plans, views) = (mail.Accounts, mail.CleanupRuns, mail.CleanupPlans);
        var lease = context.Job.Lease.ForCleanup();
        var alias = context.Job.ConnectionAlias ?? throw new InvalidOperationException("Cleanup requires a connection.");
        var start = await plans.BeginApplyAsync(context.Job.Id, lease, ct);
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
            var grant = await accounts.GetGrantAsync(alias, ct);
            IMailMoveFeature? mover = null;
            if (grant is null || grant.Revision != start.GrantRevision || !grant.CanMoveMail)
            {
                stop = "The account changed after you confirmed. Prepare a new preview.";
            }
            // The feature is a snapshot of the grant; each move still rechecks the plan, lease and grant before it is sent.
            else if ((mover = (await accounts.BindAsync(grant, ct))?.Cleanup) is null)
            {
                stop = ReconnectHalt;
            }

            for (var index = 0; index < items.Count && stop is null; index++)
            {
                var item = items[index];
                if (item.UnsubscribeSelected)
                {
                    var completed = index;
                    stop = await UnsubscribeAsync(plans, start, item, lease, receipt => ReportAsync(completed, receipt), ct);
                    if (stop is not null)
                    {
                        break;
                    }
                }
                var (outcome, reason, halt) = await MoveAsync(plans, mover!, start, item, lease, ct);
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
                    await plans.RecordOutcomeAsync(start.PlanId, item, outcome.Value, reason, CancellationToken.None);
                    if (outcome == CleanupItemOutcome.Moved)
                    {
                        changes.Publish(ownerId, MailChangeTopics.Inbox(alias));
                        if (item.ChangesFolderMembership)
                            changes.Publish(ownerId, MailChangeTopics.Folders(alias));
                    }
                }
                stop = halt;
                await ReportAsync(index + 1, receipt: false);
            }
            finished = true;
        }
        finally
        {
            await plans.FinishApplyAsync(start.PlanId,
                finished ? stop ?? "Not attempted." : "Cleanup stopped before this message.", CancellationToken.None);
        }

        // Totals come from the finished plan, which also records what an early stop left untouched.
        var view = await views.GetAsync(start.PlanId, CancellationToken.None);
        var included = view?.Groups.Where(g => !g.Excluded).ToList() ?? [];
        moved = included.Sum(g => g.Moved);
        skipped = included.Sum(g => g.Skipped);
        failed = included.Sum(g => g.Failed);
        unknown = included.Sum(g => g.Unknown);
        var approved = included.Where(g => g.Unsubscribe is { Selected: true }).ToList();
        var counts = $"Moved {moved}, skipped {skipped}, failed {failed}" + (unknown > 0 ? $", {unknown} unknown" : "") + "."
            + (approved.Count > 0
                ? $" Unsubscribe: {approved.Count(g => g.Unsubscribe!.Outcome == CleanupUnsubscribeOutcome.Succeeded)} of {approved.Count} succeeded."
                : "");
        var nothingSent = approved.Count > 0 ? "No email was sent or permanently deleted." : "Nothing was sent or permanently deleted.";
        var message = stop is null ? $"{counts} {nothingSent}" : $"Cleanup stopped early: {stop} {counts} {nothingSent}";
        // An early stop is an interruption, so the job never reads as a complete apply.
        var failedSteps = failed + unknown + UnsubscribeFailures(included) + (stop is null ? 0 : 1);
        return new JobOutcome(new JobResult(Summaries(context, payload, view), [], moved + Unsubscribed(included), failedSteps), message);

        // Each checkpoint carries per-group results, so Queue shows what moved even if the run is interrupted. A receipt is
        // saved even after cancellation, because an unsubscribe request may already have been sent.
        async Task ReportAsync(int complete, bool receipt)
        {
            var latest = await views.GetAsync(start.PlanId, receipt ? CancellationToken.None : ct);
            var groups = latest?.Groups.Where(g => !g.Excluded).ToList() ?? [];
            var result = new JobResult(Summaries(context, payload, latest), [], moved + Unsubscribed(groups),
                failed + unknown + UnsubscribeFailures(groups));
            var progress = Math.Min(95, complete * 95 / items.Count);
            if (receipt)
            {
                await context.ReportWriteReceiptAsync(context.Checkpoint + 1, progress, $"Moved {moved} of {items.Count}.", result);
            }
            else
            {
                await context.ReportAsync(context.Checkpoint + 1, progress, $"Moved {moved} of {items.Count}.", result, ct);
            }
        }
    }

    private static int Unsubscribed(IEnumerable<CleanupGroupView> groups) =>
        groups.Count(g => g.Unsubscribe is { Selected: true, Outcome: CleanupUnsubscribeOutcome.Succeeded });

    private static int UnsubscribeFailures(IEnumerable<CleanupGroupView> groups) =>
        groups.Count(g => g.Unsubscribe is { Selected: true, Outcome: CleanupUnsubscribeOutcome.Blocked
            or CleanupUnsubscribeOutcome.Failed or CleanupUnsubscribeOutcome.Attempting });

    // Activity names the signing domain and the outcome only, never the unsubscribe address.
    private static List<TabSummary> Summaries(JobContext context, DashboardJobPayload payload, CleanupPlanView? plan) =>
        plan?.Groups.Where(g => !g.Excluded).Select(g => new TabSummary($"{context.Job.Id}-{g.Key}", g.Sender,
            $"{(string.IsNullOrEmpty(g.Sender) ? "(unknown sender)" : g.Sender)} · {(string.IsNullOrEmpty(g.Subject) ? "(no subject)" : g.Subject)}"
            + $" → {g.DestinationLabel}: {g.Moved} moved, {g.Skipped} skipped, {g.Failed} failed"
            + (g.Unknown > 0 ? $", {g.Unknown} unknown" : "")
            + (g.Unsubscribe is { Selected: true } action ? $". One-click unsubscribe ({action.Domain}): {UnsubscribeLabel(action.Outcome)}" : ""),
            null, payload.Source)).ToList() ?? [];

    private static string UnsubscribeLabel(CleanupUnsubscribeOutcome? outcome) => outcome switch
    {
        null => "not started",
        CleanupUnsubscribeOutcome.Attempting => "unknown",
        CleanupUnsubscribeOutcome.Succeeded => "succeeded",
        CleanupUnsubscribeOutcome.Skipped => "skipped",
        CleanupUnsubscribeOutcome.Blocked => "blocked",
        _ => "failed"
    };

    // Sends the group's approved unsubscribe before its message moves. An unconfirmed receipt is saved before the request,
    // so a lost worker still leaves it as unknown, and the final or unknown receipt is saved even after cancellation.
    // Returns a reason to stop the run.
    private async Task<string?> UnsubscribeAsync(ICleanupPlanRuns plans, CleanupApplyStart start, CleanupApplyItem item, CleanupLease lease,
        Func<bool, Task> report, CancellationToken ct)
    {
        var (result, endpoint) = await plans.BeginUnsubscribeAsync(start.PlanId, item.MessageId, lease, ct);
        switch (result)
        {
            case CleanupStartResult.Started when endpoint is not null:
                var sent = false;
                try
                {
                    await report(false);
                    ct.ThrowIfCancellationRequested();
                    var authorization = await plans.AuthorizeUnsubscribeSendAsync(start.PlanId, item.MessageId, lease, ct);
                    if (authorization.Result is CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost)
                    {
                        throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
                    }
                    if (authorization.Result == CleanupStartResult.ConnectionChanged)
                    {
                        return ConnectionChangedHalt;
                    }
                    if (authorization.Result != CleanupStartResult.Started || authorization.Endpoint is null)
                    {
                        return authorization.Result == CleanupStartResult.Skipped ? null
                            : "This preview no longer approves that unsubscribe. Prepare a new preview.";
                    }
                    sent = true;
                    var outcome = await unsubscribe.SendAsync(authorization.Endpoint, ct);
                    await plans.RecordUnsubscribeOutcomeAsync(start.PlanId, item.MessageId, outcome, CancellationToken.None);
                }
                finally
                {
                    if (!sent)
                    {
                        await plans.RecordUnsubscribeOutcomeAsync(start.PlanId, item.MessageId, CleanupUnsubscribeOutcome.Skipped,
                            CancellationToken.None);
                    }
                    await report(true);
                }
                return null;
            case CleanupStartResult.Skipped:
                return null;
            case CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost:
                throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
            case CleanupStartResult.ConnectionChanged:
                return ConnectionChangedHalt;
            default:
                return "This preview no longer approves that unsubscribe. Prepare a new preview.";
        }
    }

    // Returns the item's outcome (null when it was no longer attemptable), and a reason to stop the run when the rest can't
    // safely continue. Attempting means unknown. Each POST is authorized right before it is sent: after any token renewal,
    // the grant, lease and message are rechecked, so a reconnect or owner change during renewal stops the write.
    private async Task<(CleanupItemOutcome? Outcome, string? Reason, string? Halt)> MoveAsync(ICleanupPlanRuns plans, IMailMoveFeature mover,
        CleanupApplyStart start, CleanupApplyItem item, CleanupLease lease, CancellationToken ct)
    {
        (CleanupItemOutcome?, string?, string?)? denied = null;
        CleanupWriteResult? moved;
        try
        {
            moved = await mover.MoveAsync(item.MessageId, item.SourceFolderId, item.DestinationId, async (retry, token) =>
                (denied = await AuthorizeAsync(plans, start, item, lease, retry, token)) is null, ct);
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException)
        {
            // Only obtaining or renewing the token throws these; the move itself reports its result.
            return RenewalFailed(ex);
        }
        if (moved is not { } result)
        {
            return denied!.Value;
        }
        return result switch
        {
            CleanupWriteResult.Moved => (CleanupItemOutcome.Moved, null, null),
            CleanupWriteResult.NotFound or CleanupWriteResult.NotInExpectedFolder => (CleanupItemOutcome.Skipped, "No longer in the expected folder.", null),
            CleanupWriteResult.Failed => (CleanupItemOutcome.Failed, "The provider rejected the move.", null),
            CleanupWriteResult.Throttled => (CleanupItemOutcome.Failed, "The provider asked Taylor OS to slow down.",
                "The provider asked Taylor OS to slow down. Prepare a new preview later."),
            CleanupWriteResult.ReconnectRequired => (CleanupItemOutcome.Failed, "The provider rejected the grant.", ReconnectHalt),
            _ => (CleanupItemOutcome.Attempting, null,
                "The provider didn't confirm a move. Check the mailbox before preparing a new preview.")
        };
    }

    // Null when the write may proceed. A skipped item is already recorded by the store.
    private async Task<(CleanupItemOutcome?, string?, string?)?> AuthorizeAsync(ICleanupPlanRuns plans, CleanupApplyStart start, CleanupApplyItem item,
        CleanupLease lease, bool retry, CancellationToken ct)
    {
        switch (await plans.MarkAttemptingAsync(start.PlanId, item.MessageId, lease, retry, ct))
        {
            case CleanupStartResult.Started:
                return null;
            case CleanupStartResult.Skipped:
                return (CleanupItemOutcome.Skipped, null, null);
            case CleanupStartResult.ConnectionChanged:
                return (retry ? CleanupItemOutcome.Failed : null, retry ? "The account changed during cleanup." : null,
                    ConnectionChangedHalt);
            case CleanupStartResult.CancelRequested or CleanupStartResult.LeaseLost:
                throw new OperationCanceledException("The cleanup was cancelled or lost its lease.");
            default:
                return (null, null, null);
        }
    }

    private const string ReconnectHalt = "Reconnect the account and enable cleanup again in Accounts.";
    private const string ConnectionChangedHalt = "The account changed during cleanup. Prepare a new preview.";

    // Renewing the token failed before any write was sent for this message.
    private (CleanupItemOutcome, string?, string?) RenewalFailed(Exception ex)
    {
        logger.LogWarning("Cleanup could not renew its access token: {ExceptionType}.", ex.GetType().Name);
        return ex switch
        {
            AccountProviderException { Failure: AccountProviderFailure.ConnectionChanged } =>
                (CleanupItemOutcome.Failed, "The account changed during cleanup.", ConnectionChangedHalt),
            AccountProviderException { Failure: AccountProviderFailure.ReconnectRequired } =>
                (CleanupItemOutcome.Failed, "The provider rejected the grant.", ReconnectHalt),
            _ => (CleanupItemOutcome.Failed, "Taylor OS couldn't renew access.", "The provider was unavailable. Prepare a new preview later.")
        };
    }
}

internal static class CleanupLeases
{
    extension(JobLease lease)
    {
        internal CleanupLease ForCleanup() => new(lease.OwnerId, lease.JobId, lease.Token);
    }
}

internal static class CleanupRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers cleanup. A preview reads only the synced Inbox copy, so it can be retried. Apply moves only the
        /// messages the owner confirmed, after revalidating each one, and never replays: a lost attempt reports its
        /// outcome as unknown. A reconnect discards previews, and confirmed cleanup that hasn't started.
        /// </summary>
        internal ITayOsBuilder AddCleanup()
        {
            var services = builder.Builder.Services;
            services.AddJob<DashboardJobPayload, BuildCleanupPreviewJobHandler>(MailJobKinds.BuildCleanupPreview, replaySafe: true,
                reconnect: JobReconnect.DeleteAll);
            // One apply job per confirmed preview.
            services.AddJob<DashboardJobPayload, ApplyCleanupPlanJobHandler>(MailJobKinds.ApplyCleanupPlan, replaySafe: false,
                idempotencyKey: request => request.PreviewJobId is { } preview ? MailAdmission.ConfirmKey(preview) : null,
                reconnect: JobReconnect.DeleteQueued);
            return builder;
        }
    }
}
