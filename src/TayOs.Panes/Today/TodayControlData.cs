using Microsoft.AspNetCore.Components;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

public sealed record TodayHighlights(CalendarAgenda? Agenda, DateTimeOffset Now, TodayTime Time, bool Loading,
    bool ShowNeedsYou, int? NeedsYouCount, string? Placeholder, string? Warning, IReadOnlyList<PaneAccessGap> MissingAccess,
    EventCallback OpenCalendar)
{
    public bool ShowAgenda { get; init; } = true;
}

public sealed record TodayAgendaData(CalendarAgenda? Agenda, DateTimeOffset Now, TodayTime Time, bool Loading, string? Placeholder,
    string? Warning, IReadOnlyList<PaneAccessGap> MissingAccess);

public sealed record TodayNeedsYouData(PaneInboxToday? Inbox, bool Busy, DateTimeOffset Now, string? Error,
    string? DismissalError, string? UndoLabel, EventCallback Undo, EventCallback<(PaneInboxMessage, PaneInboxDismissal)> Dismiss,
    EventCallback<PaneDestination> OpenMail)
{
    public bool ShowRecovery { get; init; } = true;
}

public sealed record TodaySourcesData(TodayPaneFeatures Features, CalendarAccount[]? Accounts, PaneInboxToday? Inbox,
    IReadOnlyList<WorkItemProgress> Jobs, bool Busy, TodayTime Time, string? CalendarError, string? InboxError,
    EventCallback<CalendarAccount> RefreshCalendar, EventCallback<PaneInboxMailbox> RefreshInbox,
    PaneButton? RefreshAll, string? Progress);

public sealed record TodayRecommendationsData(IReadOnlyList<TodayRecommendationRow> Rows, PaneCardActions? Actions);

public sealed record TodayRecommendationRow(object Key, string Title, string? Text, string Source, TayOs.Cards.Card? Card);

public sealed record TodaySetupData(bool Welcome, IReadOnlyList<PaneControl> Choices);
