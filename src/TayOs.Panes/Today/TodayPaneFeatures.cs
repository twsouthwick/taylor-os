namespace TayOs.Components.Panes.Today;

public sealed record TodayPaneFeatures(bool Mail, bool Calendar)
{
    public bool HasSources => Mail || Calendar;
}
