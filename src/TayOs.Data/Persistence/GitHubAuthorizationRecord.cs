namespace TayOs.Data;

/// <summary>
/// One owner's own GitHub App user authorization for Copilot (#56). Tokens are only stored protected; there is at
/// most one GitHub account per owner and it is never shared with another owner.
/// </summary>
internal sealed class GitHubAuthorizationRecord
{
    public Guid OwnerId { get; init; }
    public long GitHubUserId { get; set; }
    public string Login { get; set; } = null!;
    public Guid Revision { get; set; }
    public byte[] ProtectedTokens { get; set; } = null!;
    public DateTimeOffset ConnectedAtUtc { get; set; }
    public DateTimeOffset? ReconnectRequiredAtUtc { get; set; }
}
