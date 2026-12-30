namespace TayOs.Accounts;

public static class MailAccountAccess
{
    public const string ReadId = "mail.read";
    public const string WriteId = "mail.write";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
    public static readonly ConnectedAccountAccess Write = new(WriteId);
}
