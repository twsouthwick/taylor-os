namespace TayOs.Accounts;

public static class CalendarAccountAccess
{
    public const string ReadId = "calendar.read";
    public const string WriteId = "calendar.write";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
    public static readonly ConnectedAccountAccess Write = new(WriteId);
}
