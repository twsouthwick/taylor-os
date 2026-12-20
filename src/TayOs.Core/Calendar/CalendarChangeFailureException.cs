namespace TayOs.Calendar;

public enum CalendarChangeFailureKind { Permanent, ReconnectRequired, OutcomeUnconfirmed }

/// <summary>A calendar change failure with an error code and a message safe to show to the owner.</summary>
public sealed class CalendarChangeFailureException(string errorCode, string message,
    CalendarChangeFailureKind kind = CalendarChangeFailureKind.Permanent) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
    public CalendarChangeFailureKind Kind { get; } = kind;
}
