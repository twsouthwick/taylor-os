namespace TayOs.Components.Panes.Today;

public sealed record TodayPaneFeatures(bool Mail, bool Calendar, bool News = true)
{
    public bool HasSources => Mail || Calendar;
}
