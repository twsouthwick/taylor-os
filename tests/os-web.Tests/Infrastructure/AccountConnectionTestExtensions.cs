using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class AccountConnectionTestExtensions
{
    public static async Task<string> SaveAsync(this AccountConnections accounts, string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead) =>
        (await accounts.GetStore(provider).SaveGrantAsync(target, profile, tokens, ct, access)).Outcome;
}
