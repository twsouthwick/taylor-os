namespace TayOs.Mail;

/// <summary>Persisted destination IDs shared by cleanup plans and the Gmail adapter.</summary>
public static class GmailCleanupDestination
{
    public const string Archive = "remove-label:INBOX";
    public const string Trash = "TRASH";
}
