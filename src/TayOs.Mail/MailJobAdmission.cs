using System.Text.Json;

namespace TayOs.Mail;

/// <summary>Checks that a mail request carries only the selections its kind takes.</summary>
internal static class MailAdmission
{
    /// <summary>Matches the inbox_messages.ProviderMessageId column.</summary>
    internal const int MaxMessageIdLength = 512;

    /// <summary>One apply job per confirmed cleanup preview.</summary>
    internal static string ConfirmKey(Guid previewJobId) => $"confirm:{previewJobId:N}";

    internal static void RequireNoMessageSelection(TabWorkRequest request)
    {
        if (request.MessageId is not null)
        {
            throw new InvalidOperationException("Select a message from this owner's synced Inbox to summarize.");
        }
    }
}

/// <summary>Only a message from the owner's synced Inbox on that connection can be summarized on its own.</summary>
internal sealed class SummarizeMessagesAdmission(MailPlatform platform) : IJobAdmissionPolicy
{
    public JobKind Kind => MailJobKinds.SummarizeMessages;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        var alias = request.ConnectionAlias;
        if (request.MessageId is { } messageId && (messageId.Length is 0 or > MailAdmission.MaxMessageIdLength
            || !await InboxQueries.ReadableMessages(db, platform)
                .AnyAsync(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId, ct)))
        {
            throw new InvalidOperationException("Select a message from this owner's synced Inbox to summarize.");
        }
        return new(alias);
    }
}

/// <summary>Cleanup from a briefing must select the connection's current briefing.</summary>
internal sealed class PrepareBriefingCleanupAdmission(ProtectedCache cache, MailPlatform platform) : IJobAdmissionPolicy
{
    public JobKind Kind => MailJobKinds.PrepareBriefingCleanup;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        MailAdmission.RequireNoMessageSelection(request);
        var selection = RequireSelection(request);
        if (request.ConnectionAlias is not { } alias
            || await InboxBriefingStore.ReadCurrentAsync(db, cache, platform, alias, selection, ct) is null)
        {
            throw new InvalidOperationException("Select cleanup from the current Inbox briefing.");
        }
        return new(alias);
    }

    internal static BriefingCleanupRequest RequireSelection(TabWorkRequest request) =>
        request.Input is BriefingCleanupRequest selection && Enum.IsDefined(selection.Scope)
            ? selection : throw new InvalidOperationException("Select cleanup from the current Inbox briefing.");
}

/// <summary>
/// The owner confirms the exact, unexpired preview they reviewed; it binds one apply job, which runs on the preview's
/// connection. A repeated confirmation returns that job only for the same preview.
/// </summary>
internal sealed class ApplyCleanupPlanAdmission(ProtectedCache cache, MailPlatform platform, TimeProvider time) : IJobAdmissionPolicy
{
    public JobKind Kind => MailJobKinds.ApplyCleanupPlan;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        MailAdmission.RequireNoMessageSelection(request);
        var preview = await platform.Jobs(db).SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
            && (j.Kind == MailJobKinds.BuildCleanupPreview || j.Kind == MailJobKinds.AgenticCleanupTurn
                || j.Kind == MailJobKinds.PrepareBriefingCleanup) && j.Status == WorkItemStatus.Completed, ct)
            ?? throw new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
        var alias = preview.ConnectionAlias;
        if (preview.Kind == MailJobKinds.PrepareBriefingCleanup && (alias != request.ConnectionAlias
            || !await InboxBriefingStore.IsCurrentPreviewAsync(db, cache, platform, preview, ct)))
        {
            throw new InvalidOperationException("The Inbox briefing changed. Prepare a new review.");
        }
        return new(alias);
    }

    public async Task ValidateExistingAsync(TabWorkRequest request, JobState existing, TayOsDbContextBase db, CancellationToken ct)
    {
        if (!await db.CleanupPlans.AnyAsync(p => p.Id == request.PreviewJobId && p.ApplyJobId == existing.Id
                && p.Digest == request.ConfirmationDigest, ct))
        {
            throw new InvalidOperationException("The preview changed after you reviewed it. Review it again before applying.");
        }
    }

    public async Task OnQueuedAsync(TabWorkRequest request, Guid jobId, TayOsDbContextBase db, CancellationToken ct) =>
        await CleanupPlanStore.ConfirmAsync(db, platform, request.PreviewJobId!.Value, request.ConfirmationDigest, jobId,
            time.GetUtcNow(), ct);
}

/// <summary>Automatic triage runs only for a consented mailbox whose latest sync isn't triaged, under that consent.</summary>
internal sealed class TriageInboxAdmission(MailPlatform platform) : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => MailJobKinds.TriageInbox;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        MailAdmission.RequireNoMessageSelection(request);
        var alias = request.ConnectionAlias ?? throw new InboxTriageNotDueException();
        var active = await platform.Jobs(db).Where(j => j.Kind == MailJobKinds.TriageInbox && j.ConnectionAlias == alias
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
            .OrderBy(j => j.Sequence).Select(j => j.Payload).FirstOrDefaultAsync(ct);
        if (active is not null)
        {
            if (await InboxTriageStore.ReadCurrentConsentAsync(db, platform, alias, ct) != InboxTriageJob.ReadPayload(active).Input)
                throw new InboxTriageNotDueException();
            return new(alias);
        }
        var consent = await InboxTriageStore.Due(db, platform).Where(s => s.MailboxAlias == alias)
            .Select(s => s.ConsentId).SingleOrDefaultAsync(ct) ?? throw new InboxTriageNotDueException();
        return new(alias)
        {
            Payload = JsonSerializer.Serialize(new JobPayload<Guid>(request.Source, request.Title, request.Description, consent))
        };
    }

    public async Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var job = await platform.Jobs(db).SingleOrDefaultAsync(j => j.Id == originalJobId, ct);
        return job?.ConnectionAlias is { } alias
            && await InboxTriageStore.ReadCurrentConsentAsync(db, platform, alias, ct) == InboxTriageJob.ReadPayload(job.Payload).Input;
    }
}

internal static class MailJobAdmissionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailJobAdmission()
        {
            var services = builder.Builder.Services;
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, SummarizeMessagesAdmission>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, PrepareBriefingCleanupAdmission>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, ApplyCleanupPlanAdmission>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TriageInboxAdmission>());
            return builder;
        }
    }
}
