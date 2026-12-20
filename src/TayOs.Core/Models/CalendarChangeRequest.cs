namespace TayOs.Models;

public sealed record CalendarSelection(string Connection, string CalendarId);

public sealed record CalendarChangeRequest(CalendarSelection Destination, DateOnly From, DateOnly? Until,
    CalendarSelection? Source = null, bool RemoveMissing = false)
{
    public const int MaxDays = 366;

    public void Validate()
    {
        _ = GetWindow();
        if (!Valid(Destination) || Source is { } source && !Valid(source)
            || Source == Destination || Source is null && RemoveMissing)
        {
            throw new CalendarChangeRejectedException("Select a destination and, for import, a different source calendar.");
        }

        static bool Valid(CalendarSelection? selection) =>
            selection is not null && !string.IsNullOrWhiteSpace(selection.Connection) && selection.Connection.Length <= 120
            && !string.IsNullOrWhiteSpace(selection.CalendarId) && selection.CalendarId.Length <= 1024;
    }

    public (DateTimeOffset Start, DateTimeOffset End) GetWindow()
    {
        var end = Until?.DayNumber ?? From.DayNumber + MaxDays;
        if (From.DayNumber == 0 || end >= DateOnly.MaxValue.DayNumber
            || end - From.DayNumber is < 1 or > MaxDays)
        {
            throw new CalendarChangeRejectedException($"Choose a UTC date range of 1 to {MaxDays} days.");
        }

        return (new(From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            new(DateOnly.FromDayNumber(end).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)));
    }
}

public sealed class CalendarChangeRejectedException(string message) : InvalidOperationException(message);
