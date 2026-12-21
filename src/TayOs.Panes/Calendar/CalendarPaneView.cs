namespace TayOs.Components.Panes.Calendar;

public sealed class CalendarPaneView : ControlPaneView<CalendarTab>, IPaneView
{
    public override string Id => "calendar";
    public override string Title => "Calendar";
    public override string Icon => "▦";
}
