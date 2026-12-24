using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsSection(IServiceProvider services) : SettingsSectionView<AccountsTab>
{
    public override string Id => AccountSetupLinks.Section;
    public override string Title => "Accounts";
    public override string Icon => "◉";
    public override IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } = [PaneDetailRoute.ForSection(AccountSetupLinks.AddSection)];
    public override UserFeatureRequirement ConfiguredWhen { get; } =
        UserFeatureRequirement.Any<IConnectedAccount>((user, ct) => user.ReadAccountsAsync(ct))
            .Or(UserFeatureRequirement.Any<AccountProviderUnavailable>());

    public override IEnumerable<PaneControl> SetupActions
    {
        get
        {
            if (services.GetRequiredService<IAccountsPaneSource>().EnabledProviders.Count > 0)
            {
                yield return new PaneButtonControl("connect-account", PaneRegion.Main, new("Connect an account", default)
                {
                    Href = AccountSetupLinks.Open(returnTo: ""),
                    SameTab = true,
                    Kind = PaneActionKind.Primary
                });
            }
        }
    }
}
