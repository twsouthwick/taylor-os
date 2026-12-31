using TayOs.Accounts;

namespace TayOs.Media;

public static class MediaAccountAccess
{
    public const string ReadId = "media.read";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
}
