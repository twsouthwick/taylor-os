using TayOs.Accounts;

namespace TayOs.Notifications;

public static class NotificationsAccountAccess
{
    public const string ReadId = "notifications.read";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
}
