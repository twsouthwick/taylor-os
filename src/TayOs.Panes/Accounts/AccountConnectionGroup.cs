using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountConnectionGroup(AccountPaneProviders providers) : IConnectionGroup
{
    public string Id => AccountSetupLinks.Section;
    public string Title => "Accounts";
    public string Icon => "◉";
    public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.Account(), ChangeTopic.Jobs, IUserProviders.Changed];
    public bool ClaimsService(IntegrationProvider provider) =>
        providers.Registered?.Contains(provider.Id) ?? providers.ById.ContainsKey(provider.Id);
    public ConnectionDetail AddAction => new("Connect an account",
        [new OwnedConnectionControl<AccountsTab>("connect-account", new(ConnectionDetailKind.Add))]);
    public string AddDescription => "Bring in mail, calendars or tasks.";
    public ConnectionDetail GroupDetail => new("About connected accounts",
        [new OwnedConnectionControl<AccountsTab>("accounts-about", new(ConnectionDetailKind.Group))]);
    public IReadOnlyList<PaneControl> RowDetail(string itemId) =>
        [new OwnedConnectionControl<AccountsTab>($"account-{itemId}", new(ConnectionDetailKind.Row, itemId))];

    // Accounts' details hold Change access, Update credentials and Mail folders, which need the room.
    public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
        selection.Kind == ConnectionDetailKind.Group ? PaneDetailPresentation.Sheet : PaneDetailPresentation.TallSheet;

    public async Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct)
    {
        var accounts = await user.ReadAccountsAsync(ct);
        var rows = accounts.Where(account => account.Features.Get<LocalAccount>() is null)
            .Select(account => new ConnectionRow(account.Alias, account.DisplayName, account.Provider.Label,
                Recovery(account, providers)?.Attention(context.WorkItems)))
            .Concat(Unavailable(user).Select(account => new ConnectionRow(account.Alias, account.DisplayName,
                account.DisabledProviderName ?? providers.ById.GetValueOrDefault(account.ProviderId)?.Label ?? "Saved account",
                UnavailableAttention)))
            .ToArray();
        return ConnectionGroupRows.Saved(rows);
    }

    internal static IEnumerable<AccountProviderUnavailable> Unavailable(ITayOsUser user) =>
        user.Features.GetAll<AccountProviderUnavailable>().Where(account => user.Account(account.Alias) is null);

    internal static ConnectionAttention UnavailableAttention { get; } =
        new("Provider unavailable", "This saved account's provider is unavailable.");

    internal static ConnectionAttention UnreadableAttention { get; } =
        new("Needs reconnect", "Taylor OS can't read this account's saved sign-in. Reconnect this account.");

    internal static AccountRecovery? Recovery(IConnectedAccount account, AccountPaneProviders providers) =>
        account.Features.Get<AccountGrantUnreadable>() is not null
            ? new(account.Alias, account.DisplayName, false, false, UnreadableAttention)
            : providers.ById.TryGetValue(account.Provider.Id, out var provider)
            ? new(account.Alias, account.DisplayName, provider.CredentialFields is not null,
                account.Features.Get<AccountCredentialUpdateRequired>() is not null,
                Key: account.Features.Get<AccountKeyCredential>()) : null;

    internal sealed record AccountRecovery(string Alias, string DisplayName, bool HasCredentialFields, bool RequiresCredentials,
        ConnectionAttention? Override = null, AccountKeyCredential? Key = null)
    {
        internal ConnectionAttention? Attention(IReadOnlyList<WorkItemProgress> jobs) => Override ?? (Key is not null
            ? RequiresCredentials || Key.IsExpired ? new("Update key", "Update the saved key to use this account again.") : null
            : HasCredentialFields
                ? RequiresCredentials ? new("Update credentials", "Update the saved credentials to use this account again.") : null
                : RequiresCredentials || AccountsTab.LatestJobRequiresReconnect(jobs, Alias)
                    ? new("Reconnect needed", "Sign in again to restore access to this account.") : null);
    }
}
