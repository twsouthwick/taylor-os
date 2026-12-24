using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsPaneView : ControlPaneView<AccountsTab>, IPaneView
{
    public const string PaneId = AccountSetupLinks.AccountsPath;
    private static readonly PaneDetailRoute[] Routes =
    [
        new("{section}", PaneRouteParameter.Create<string>("section",
            (string segment, out string section) => { section = segment; return section == AccountSetupLinks.AddSection; },
            (destination, section) => destination with { Section = section },
            destination => destination.Section))
    ];

    public override string Id => PaneId;
    public override string Title => "Accounts";
    public override string Icon => "◉";
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;

    public static void RegisterServices(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodaySetupSource, AccountsTodaySetup>());
}
