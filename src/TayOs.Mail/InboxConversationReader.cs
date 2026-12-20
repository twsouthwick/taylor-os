namespace TayOs.Mail;

internal static class InboxConversationReader
{
    /// <summary>The triage failure for a conversation that couldn't be read or summarized in full.</summary>
    internal static JobFailedException IncompleteThread() => new("incomplete_thread",
        "A conversation could not be read in full. Its last good summary was kept.");
}
