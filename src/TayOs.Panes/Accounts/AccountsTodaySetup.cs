using TayOs.Models;

namespace TayOs.Components.Panes.Accounts;

internal sealed class AccountsTodaySetup(IAccountsPaneSource connections) : ITodaySetupSource
{
    public TodaySetupChoice? Choice => connections.EnabledProviders.Count > 0
        ? new("Connect an account", AccountSetupLinks.Open(returnTo: ""), Primary: true)
        : null;

    public IReadOnlyList<ChangeTopic> Topics { get; } = [ChangeTopic.Account()];

    public async Task<bool> HasSourcesAsync(CancellationToken ct) => (await connections.ListAsync(ct)).Length > 0;
}
