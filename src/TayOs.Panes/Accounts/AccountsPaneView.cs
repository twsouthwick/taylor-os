namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsPaneView : ControlPaneView<AccountsTab>, IPaneView
{
    public override string Id => "accounts";
    public override string Title => "Accounts";
    public override string Icon => "◉";
    public PaneGroup Group => PaneGroup.Manage;
}
