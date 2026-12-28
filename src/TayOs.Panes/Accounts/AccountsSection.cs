using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed record AccountPaneProviders(IReadOnlyDictionary<string, AccountProvider> ById)
{
    public IReadOnlySet<string>? Registered { get; init; }
}

public sealed class AccountsSection(AccountPaneProviders providers) : SettingsSectionView<AccountsTab>, IOnboardingSource
{
    public sealed class Group(AccountPaneProviders providers) : IProviderGroup
    {
        public string Id => AccountSetupLinks.Section;
        public string Title => "Accounts";
        public string Description => "Bring in mail, calendars, and tasks from your accounts.";
        public bool Claims(IntegrationProvider provider) =>
            providers.Registered?.Contains(provider.Id) ?? providers.ById.ContainsKey(provider.Id);
        public PaneButton NextStep => ConnectAccount;
        public PaneButton Configure(IntegrationProvider provider) =>
            new("Manage accounts", default) { Href = AccountSetupLinks.ForProvider(provider.Id), SameTab = true };
        public string? SetupNotice(IntegrationProvider provider) => providers.ById.ContainsKey(provider.Id)
            ? null : "New connections are not configured on this server.";
    }

    private static PaneButton ConnectAccount { get; } = new("Connect an account", default)
    {
        Href = AccountSetupLinks.Open(returnTo: ""),
        SameTab = true,
        Kind = PaneActionKind.Primary
    };

    public override string Id => AccountSetupLinks.Section;
    public override string Title => "Accounts";
    public override string Summary => "Connect mail, calendar and task accounts";
    public override string Icon => "◉";
    public override IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } = [PaneDetailRoute.ForSection(AccountSetupLinks.AddSection)];
    public override UserFeatureRequirement ConfiguredWhen { get; } =
        UserFeatureRequirement.Any<IConnectedAccount>((user, ct) => user.ReadAccountsAsync(ct))
            .Or(UserFeatureRequirement.Any<AccountProviderUnavailable>());

    public override IEnumerable<PaneControl> SetupActions => providers.ById.Count == 0 ? [] :
        [new PaneButtonControl("connect-account", PaneRegion.Main, ConnectAccount)];

    IReadOnlyList<ChangeTopic> IOnboardingSource.ChangeTopics => [ChangeTopic.Account()];

    public async Task<OnboardingContribution> ReadOnboardingAsync(ITayOsUser user, IReadOnlyList<IntegrationProviderChoice> choices,
        string returnPath, CancellationToken ct)
    {
        var setup = OnboardingCard.ForProviders("connect-account", "Connect an account",
            "Bring in mail, calendars or tasks. You decide what Taylor OS can access.",
            new("Add account", default) { Href = AccountSetupLinks.Open(returnTo: returnPath), SameTab = true },
            choices.Where(choice => providers.ById.ContainsKey(choice.Provider.Id)));

        var accounts = await user.ReadAccountsAsync(ct);
        var unavailable = user.Features.GetAll<AccountProviderUnavailable>().Where(account => user.Account(account.Alias) is null);
        var recovery = new List<OnboardingCard>();
        foreach (var account in unavailable)
        {
            recovery.Add(new($"recover-{account.Alias}", account.DisplayName,
                account.ResumeRequired ? "This saved account is paused. Manage it to resume access."
                    : "This saved account's provider is unavailable.",
                Manage(account.Alias)));
        }

        var connected = accounts.Where(account => providers.ById.ContainsKey(account.Provider.Id))
            .Select(account => (account.Alias, account.DisplayName,
                Credentials: providers.ById[account.Provider.Id].CredentialFields is not null,
                RequiresCredentials: account.Features.Get<AccountCredentialUpdateRequired>() is not null)).ToArray();
        return new(accounts.Count + recovery.Count, setup, jobs =>
            recovery.Concat(connected.Where(account => account.RequiresCredentials
                    || (!account.Credentials && AccountsTab.LatestJobRequiresReconnect(jobs, account.Alias)))
                .Select(account => new OnboardingCard($"recover-{account.Alias}", account.DisplayName,
                    account.Credentials ? "Update the saved credentials to use this account again."
                        : "Sign in again to restore access to this account.",
                    Manage(account.Alias, "Repair account")))));

        static PaneButton Manage(string alias, string label = "Manage account") => new(label, default)
        {
            Href = $"./{AccountSetupLinks.AccountsPath}#{AccountSetupLinks.AccountAnchor(Uri.EscapeDataString(alias))}",
            SameTab = true
        };
    }
}
