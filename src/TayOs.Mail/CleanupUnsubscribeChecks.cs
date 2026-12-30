
namespace TayOs.Mail;

/// <summary>
/// Checks a saved preview's one-click unsubscribe candidates against their raw messages. Runs in the preview job after the
/// plan is saved: each read is read-only, rechecks the job's lease and the preview's grant first, and the results are saved
/// on the plan with nothing selected. A check that can't run leaves its groups unchecked rather than failing the preview.
/// </summary>
internal sealed partial class CleanupUnsubscribeChecks(MailAccounts accounts, ICleanupPlanRuns plans,
    IOneClickUnsubscribeVerifier verifier, ILogger<CleanupUnsubscribeChecks> logger)
{
    public async Task<CleanupPlanView> RunAsync(string alias, Guid grantRevision, CleanupPlanView plan, CleanupLease lease,
        CancellationToken ct)
    {
        if (plan.Status != CleanupPlanStatus.Prepared)
        {
            return plan;
        }
        var candidates = await plans.UnsubscribeCandidatesAsync(plan.Id, ct);
        if (candidates.Count == 0)
        {
            return plan;
        }

        IReadOnlyDictionary<string, OneClickUnsubscribeResult> results;
        try
        {
            results = (await accounts.BindAsync(alias, grantRevision, ct))?.RawMessages is { } messages
                ? await verifier.VerifyCandidatesAsync(messages, candidates,
                    token => plans.EnsureUnsubscribeCheckCurrentAsync(alias, grantRevision, lease, token), ct)
                : new Dictionary<string, OneClickUnsubscribeResult>();
        }
        catch (UnsubscribeCheckStoppedException)
        {
            LogStopped(logger, "connection_changed");
            return plan;
        }
        catch (AccountProviderException ex)
        {
            LogStopped(logger, ex.Failure.ToString());
            results = new Dictionary<string, OneClickUnsubscribeResult>();
        }

        var checks = candidates.Select(c => (c, results.GetValueOrDefault(c.GroupKey) ?? OneClickUnsubscribeResult.NotChecked)).ToList();
        return await plans.SaveUnsubscribeChecksAsync(plan.Id, lease, checks, ct) ?? plan;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "One-click unsubscribe checks for a preview stopped: {Reason}.")]
    private static partial void LogStopped(ILogger logger, string reason);
}
