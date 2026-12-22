using Microsoft.AspNetCore.Components;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed record AccountCalendarChange(string Alias, string CalendarId, bool Included);
/// <summary>A failed calendar selection change. Its ID re-renders the account's checkboxes from the saved selection.</summary>
public sealed record AccountCalendarError(string Alias, string Message, int Id);

public sealed record AccountListData(IReadOnlyList<PaneAccount> Accounts, IReadOnlyDictionary<string, CalendarAccount> Calendars,
    bool CalendarBusy, AccountCalendarError? CalendarError, EventCallback<AccountCalendarChange> SetIncluded)
{
    public PaneViewContext? FolderContext { get; init; }
}
