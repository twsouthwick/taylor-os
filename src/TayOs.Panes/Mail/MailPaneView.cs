using System.Buffers.Text;
using System.Text;

namespace TayOs.Components.Panes.Mail;

public sealed class MailPaneView : ControlPaneView<MailTab>, IPaneView
{
    public const string PaneId = "mail";
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    // The message key is the provider's message ID as unpadded base64url, so IDs with path separators stay one segment.
    private static readonly PaneDetailRoute[] Routes =
    [
        new("accounts/{accountAlias}/messages/{messageKey}",
            PaneRouteParameter.Create<string>("accountAlias",
                (string segment, out string alias) => { alias = segment; return true; },
                (destination, alias) => destination with { Account = alias },
                destination => destination.Account),
            PaneRouteParameter.Create<string>("messageKey", TryDecodeMessageKey,
                (destination, id) => destination with { ItemId = id },
                destination => destination.ItemId is { Length: > 0 } id ? Base64Url.EncodeToString(Encoding.UTF8.GetBytes(id)) : null))
    ];

    public override string Id => PaneId;
    public override string Title => "Mail";
    public override string Icon => "✉";
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<InboxDigestCard>("inbox-digest", PaneRegion.Side)];

    private static bool TryDecodeMessageKey(string segment, out string id)
    {
        id = "";
        if (!Base64Url.IsValid(segment, out var length) || length == 0)
            return false;
        var bytes = new byte[length];
        if (Base64Url.DecodeFromChars(segment, bytes) != length)
            return false;
        try
        {
            id = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        // Only the canonical key matches, so each message has one URL.
        return Base64Url.EncodeToString(bytes) == segment;
    }
}
