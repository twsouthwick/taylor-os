using TayOs.Accounts;

namespace TayOs.Home;

public static class HomeAccountAccess
{
    public const string ReadId = "home.read";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
}
