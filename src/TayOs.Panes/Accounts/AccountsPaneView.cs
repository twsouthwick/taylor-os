namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsPaneView : ControlPaneView<AccountsTab>, IPaneView
{
    public const string PaneId = "accounts";
    public override string Id => PaneId;
    public override string Title => "Accounts";
    public override string Icon => "◉";
    public PaneGroup Group => PaneGroup.Manage;
}
