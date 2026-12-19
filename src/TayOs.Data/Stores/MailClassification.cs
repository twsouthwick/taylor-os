namespace TayOs.Services;

public enum MailCategory
{
    Reply,
    TakeAction,
    Verify,
    Read,
    None,
    // Saved user feedback, not a classification outcome.
    NotForMe,
    NeedsMe
}

/// <summary>The only cleanup suggestions a classification may return. Suggestions are never applied automatically.</summary>
public enum MailSuggestion
{
    Keep,
    Archive,
    Delete
}

public sealed record MailClassification(string MessageId, string Subject, MailCategory Category, string Reason,
    MailSuggestion Suggestion = MailSuggestion.Keep);
