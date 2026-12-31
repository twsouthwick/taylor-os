using TayOs.Accounts;
using TayOs.Home;
using TayOs.Services;

namespace TayOs.Components.Panes.Home;

/// <summary>The read-only Home pane: the owner's chosen Home Assistant entities, grouped by their room labels.</summary>
public sealed class HomePaneView : ControlPaneView<HomeTab>, IPaneView
{
    public const string PaneId = "home";

    public override string Id => PaneId;
    public override string Title => "Home";
    public override string Icon => "⌂";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IHomeStateReader>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public AccountSetupIntent AccountSetup => new(HomeAccountAccess.Read,
        "Read-only Home access lets Taylor OS show the devices you choose without controlling them.", "Open Home");
}

/// <summary>Where the owner searches their server and chooses which entities the Home pane shows.</summary>
public sealed class HomeDevicesPaneView : ControlPaneView<HomeDevicesTab>, IPaneView
{
    public const string PaneId = "home-devices";

    public override string Id => PaneId;
    public override string Title => "Home devices";
    public override string Icon => "⌂";
    public PaneGroup Group => PaneGroup.Manage;
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IHomeEntityCatalog>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public AccountSetupIntent AccountSetup => new(HomeAccountAccess.Read,
        "Read-only Home access lets Taylor OS show the devices you choose without controlling them.", "Choose devices");
}
