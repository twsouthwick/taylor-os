using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.Calendar;

public sealed record CalendarChoice(string Value, string Label, CalendarSelection Selection);

public sealed record CalendarChangeDraft(bool Import = true, string? Source = null, string? Destination = null,
    DateOnly? From = null, DateOnly? Until = null, bool RemoveMissing = false);

public sealed record CalendarChangeFormData(IReadOnlyList<CalendarChoice> Choices, CalendarChangeDraft Draft,
    bool Busy, EventCallback<CalendarChangeDraft> DraftChanged, EventCallback Preview);

public sealed record CalendarJobReviewData(WorkItemProgress Job, string? Review, PaneButton? Apply, EventCallback Cancel);
