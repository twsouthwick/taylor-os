using TayOs.Services;

namespace TayOs.Mail;

/// <summary>Describes cached Inbox threads without requiring a live connection or a token.</summary>
public sealed record MailThreadSource(MessageSourceKind Kind);

/// <summary>How a successful cleanup write changes cached folder membership.</summary>
public enum MailCleanupCacheEffect { RemoveSource, RemoveSourceAndKeepOtherMemberships, RemoveAll }

/// <summary>A stable provider destination ID and its display and cache behavior.</summary>
public sealed record MailCleanupDestination(string Id, string Label, MailCleanupCacheEffect CacheEffect,
    string? FolderLabel = null);

/// <summary>Describes a provider's cleanup behavior. This metadata does not authorize any write.</summary>
public sealed record MailCleanupFeature(MailCleanupDestination Archive, MailCleanupDestination Delete,
    string? ExcludedFolderId = null)
{
    public MailCleanupDestination? Destination(MailSuggestion suggestion) => suggestion switch
    {
        MailSuggestion.Archive => Archive,
        MailSuggestion.Delete => Delete,
        _ => null,
    };

    public MailCleanupDestination? FindDestination(string id) =>
        id == Archive.Id ? Archive : id == Delete.Id ? Delete : null;
}
