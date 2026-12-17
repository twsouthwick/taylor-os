namespace TayOs.Components.Panes.Accounts;

internal sealed class AccountsPaneView : PaneView<AccountsTab>, IPaneView
{
    public override string Id => "accounts";
    public override string Title => "Accounts";
    public override string Icon => "◉";
}
