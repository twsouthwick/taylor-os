namespace TayOs.Data;

public sealed class MailboxSelectionState
{
    public string? SelectedAlias { get; set; }
    public string Provider { get; set; } = "personal";
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
