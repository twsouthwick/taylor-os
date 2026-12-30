namespace TayOs.Accounts;

public static class TasksAccountAccess
{
    public const string ReadId = "tasks.read";
    public const string WriteId = "tasks.write";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
    public static readonly ConnectedAccountAccess Write = new(WriteId);
}
