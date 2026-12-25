using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

public sealed class CalendarPaneView : ControlPaneView<CalendarTab>, IPaneView
{
    public const string PaneId = "calendar";
    public override string Id => PaneId;
    public override string Title => "Calendar";
    public override string Icon => "▦";
    public PaneVisibility Visibility => PaneVisibility.WhenUserHas<IConnectedAccount, ICalendarReadFeature>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public AccountSetupIntent AccountSetup => new(ConnectedAccountAccess.CalendarRead,
        "Read-only calendar access lets Taylor OS show your schedule without changing events.", "Open Calendar");
}
