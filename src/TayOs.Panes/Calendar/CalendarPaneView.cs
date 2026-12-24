using TayOs.Accounts;

namespace TayOs.Components.Panes.Calendar;

public sealed class CalendarPaneView : ControlPaneView<CalendarTab>, IPaneView
{
    public const string PaneId = "calendar";
    public override string Id => PaneId;
    public override string Title => "Calendar";
    public override string Icon => "▦";
    public AccountSetupIntent AccountSetup => new(ConnectedAccountAccess.CalendarRead,
        "Read-only calendar access lets Taylor OS show your schedule without changing events.", "Open Calendar");
}
