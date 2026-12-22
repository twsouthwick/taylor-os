namespace TayOs.Models;

public enum BriefingSection { NeedsYou, Fyi, Junk, Handled }
public enum BriefingCleanupScope { All, Fyi, Junk }

public sealed record BriefingAction(string Text, bool Done = false);

public sealed record BriefingMessage(string Id, int ContentVersion, string Sender, string Subject,
    BriefingSection OriginalSection, BriefingSection Section, string Summary, string Why,
    IReadOnlyList<BriefingAction> Actions, bool CanCleanUp, bool Keep = false)
{
    public bool KeepLocked { get; init; }
    public bool Stale { get; init; }
    public string? FolderName { get; init; }

    public bool CanMove => CanCleanUp && !Keep && !KeepLocked && OriginalSection != BriefingSection.NeedsYou
        && Section is BriefingSection.Fyi or BriefingSection.Junk;
}

public sealed record BriefingGroup(string Title, string Summary, IReadOnlyList<string> Ids);

public sealed record BriefingCorrection(int ContentVersion, BriefingSection? Section, bool Keep, IReadOnlyList<string> DoneActions);

public sealed record InboxBriefing(Guid JobId, Guid Revision, Guid GrantRevision, DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<BriefingMessage> Messages, IReadOnlyList<BriefingGroup> Groups, int Omitted)
{
    public bool UsesSavedDispositions { get; init; }
    public bool Automatic { get; init; }

    // Corrections include current-version messages outside the bounded briefing window.
    public IReadOnlyDictionary<string, BriefingCorrection> Corrections { get; init; } =
        new Dictionary<string, BriefingCorrection>(StringComparer.Ordinal);
}

public sealed record InboxTriageStatus(Guid GrantRevision, bool Enabled, bool WaitingForSync, bool InProgress,
    DateTimeOffset? LastCompleteAtUtc, string? Error);

public sealed record InboxDigestSummary(bool Automatic, int Total, int Fyi = 0, int Junk = 0);

public sealed record BriefingCleanupRequest(Guid BriefingId, Guid Revision, BriefingCleanupScope Scope, bool DeleteFyi);
