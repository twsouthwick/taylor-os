using TayOs.Accounts;

namespace TayOs.Services;

/// <summary>
/// The current owner's connected accounts that lack an access area their configured provider could grant, such as calendar
/// read access on an account connected for mail only. The host supplies it, because it owns provider configuration.
/// </summary>
public interface IConnectedAccountAccessGaps
{
    Task<IReadOnlyList<ConnectedAccountAccessGap>> ReadMissingAsync(ConnectedAccountAccess access, CancellationToken ct);
}

public sealed record ConnectedAccountAccessGap(string Alias, string DisplayName, ConnectedAccountAccess Access)
{
    public string? AccessLabel { get; init; }
}
