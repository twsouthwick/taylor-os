using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

public sealed record BriefingOriginal(string Preview, string? OutlookUrl);

public enum BriefingEditKind { Handled, NotForMe, NeedsMe, Keep, Include, CompleteAction, ReopenAction }

public sealed record BriefingEdit(BriefingEditKind Kind, IReadOnlyList<string> Ids, int? ActionIndex = null);

public interface IInboxBriefingInputs
{
    Task<IReadOnlyList<PaneInboxMailbox>> MailboxesAsync(CancellationToken ct);
    Task<InboxBriefing?> ReadAsync(string alias, CancellationToken ct);
    Task<InboxDigestSummary?> ReadDigestAsync(string alias, CancellationToken ct);
    Task<InboxBriefing?> ReadAutomaticPageAsync(string alias, int offset, int count, CancellationToken ct);
    Task<InboxTriageStatus?> TriageStatusAsync(string alias, CancellationToken ct);
    Task<bool> SetTriageConsentAsync(string alias, Guid disclosedGrant, bool enabled, CancellationToken ct);
    Task<BriefingOriginal?> ReadOriginalAsync(string alias, BriefingMessage message, CancellationToken ct);
    Task<bool> UpdateAsync(string alias, Guid revision, BriefingEdit edit, CancellationToken ct);
    Task<PaneCleanupPlan?> ReadPlanAsync(string alias, Guid planId, CancellationToken ct);
    Task<PaneCleanupPlan?> SelectAsync(string alias, Guid planId, string key, bool selected, CancellationToken ct);
    Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string key, bool selected, CancellationToken ct);
}
