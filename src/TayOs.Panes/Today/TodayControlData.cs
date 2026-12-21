using Microsoft.AspNetCore.Components;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

public sealed record TodayHighlights(CalendarAgenda? Agenda, DateTimeOffset Now, TodayTime Time, bool Loading,
    bool ShowNeedsYou, int? NeedsYouCount);

public sealed record TodayAgendaData(CalendarAgenda? Agenda, DateTimeOffset Now, TodayTime Time, bool Loading, string? Placeholder,
    string? Warning, EventCallback OpenCalendar, IReadOnlyList<PaneAccessGap> MissingAccess)
{
    /// <summary>Shows a link to Settings › Accounts when the owner has calendars but none is selected.</summary>
    public EventCallback? ChooseCalendars { get; init; }
}

public sealed record TodayNeedsYouData(PaneInboxToday? Inbox, bool Busy, DateTimeOffset Now, string? Error,
    string? DismissalError, string? UndoLabel, EventCallback Undo, EventCallback<(PaneInboxMessage, PaneInboxDismissal)> Dismiss,
    EventCallback<PaneDestination> OpenMail);

public sealed record TodaySourcesData(TodayPaneFeatures Features, CalendarAccount[]? Accounts, PaneInboxToday? Inbox,
    IReadOnlyList<WorkItemProgress> Jobs, bool Busy, TodayTime Time, string? CalendarError, string? InboxError,
    EventCallback<CalendarAccount> RefreshCalendar, EventCallback<PaneInboxMailbox> RefreshInbox);
