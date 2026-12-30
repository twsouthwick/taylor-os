using TayOs.Models;

namespace TayOs.Mail;

public sealed record BriefingInput(string Id, int ContentVersion, string Sender, string Subject, string Preview,
    BriefingSection Section, bool CanCleanUp, string? FolderName = null);

public sealed record BriefingSnapshot(Guid GrantRevision, IReadOnlyList<BriefingInput> Messages,
    IReadOnlyDictionary<string, BriefingCorrection> Corrections);

/// <summary>Reads the current owner's saved briefing inputs without writing mailbox state.</summary>
public interface IInboxBriefingSource
{
    Task<BriefingSnapshot?> ReadInputsAsync(string alias, int limit, CancellationToken ct);
}
