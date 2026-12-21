namespace TayOs.Components.Panes;

/// <summary>The stable palette index of a calendar, shared by the Calendar pane and calendar settings.</summary>
public static class CalendarColors
{
    public const int Count = 8;

    public static int Of(string account, string calendarId)
    {
        // Unlike string.GetHashCode(), this remains stable across sessions and processes.
        uint hash = 2166136261;
        foreach (var part in new[] { account, calendarId })
        {
            foreach (var character in part)
                hash = unchecked((hash ^ character) * 16777619);
            hash = unchecked(hash * 16777619);
        }
        return (int)(hash % Count);
    }
}
