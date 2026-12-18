namespace TayOs.Models;

public sealed record CalendarSelection(string Connection, string CalendarId);

public sealed record CalendarChangeRequest(CalendarSelection Destination, DateOnly From, DateOnly? Until,
    CalendarSelection? Source = null, bool RemoveMissing = false)
{
    public const int MaxDays = 366;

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
