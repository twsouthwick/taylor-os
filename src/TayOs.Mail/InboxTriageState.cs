namespace TayOs.Mail;

internal sealed class InboxTriageState : IOwnedEntity
{
    internal const int CurrentConsentVersion = 2;

    public Guid OwnerId { get; init; }
    public string MailboxAlias { get; init; } = null!;
    public Guid GrantRevision { get; set; }
    public Guid? ConsentId { get; set; }
    public int? ConsentVersion { get; set; }
    public Guid? SyncId { get; set; }
    public Guid? SweepId { get; set; }
    public Guid? CompletedSyncId { get; set; }
    public string? AfterThread { get; set; }
    public Guid? ReportId { get; set; }
    public Guid Revision { get; set; }
    public DateTimeOffset? ReportedAtUtc { get; set; }
    public DateTimeOffset? LastCompleteAtUtc { get; set; }
    public string? SweepError { get; set; }
    public string? LastError { get; set; }
    public string? Corrections { get; set; }
}
