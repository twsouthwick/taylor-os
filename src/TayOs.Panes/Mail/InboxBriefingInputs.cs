using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

public sealed record BriefingOriginal(string Preview, string? OutlookUrl);

public enum BriefingEditKind { Handled, NotForMe, NeedsMe, Keep, Include, CompleteAction, ReopenAction }

public sealed record BriefingEdit(BriefingEditKind Kind, IReadOnlyList<string> Ids, int? ActionIndex = null);

public interface IInboxBriefingInputs
{
    Task<IReadOnlyList<PaneInboxMailbox>> MailboxesAsync(Guid owner, CancellationToken ct);
    Task<InboxBriefing?> ReadAsync(Guid owner, string alias, CancellationToken ct);
    Task<InboxDigestSummary?> ReadDigestAsync(Guid owner, string alias, CancellationToken ct);
    Task<InboxBriefing?> ReadAutomaticPageAsync(Guid owner, string alias, int offset, int count, CancellationToken ct);
    Task<InboxTriageStatus?> TriageStatusAsync(Guid owner, string alias, CancellationToken ct);
    Task<bool> SetTriageConsentAsync(Guid owner, string alias, Guid disclosedGrant, bool enabled, CancellationToken ct);
    Task<BriefingOriginal?> ReadOriginalAsync(Guid owner, string alias, BriefingMessage message, CancellationToken ct);
    Task<bool> UpdateAsync(Guid owner, string alias, Guid revision, BriefingEdit edit, CancellationToken ct);
    Task<PaneCleanupPlan?> ReadPlanAsync(Guid owner, string alias, Guid planId, CancellationToken ct);
    Task<PaneCleanupPlan?> SelectAsync(Guid owner, string alias, Guid planId, string key, bool selected, CancellationToken ct);
}
