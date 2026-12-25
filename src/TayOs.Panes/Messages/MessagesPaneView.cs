using System.Buffers.Text;
using System.Text;
using TayOs.Accounts;
using TayOs.Mail;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

public sealed class MessagesPaneView : ControlPaneView<MessagesTab>, IPaneView
{
    public const string PaneId = "messages";
    private const int MaxThreadKeyLength = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Thread keys are opaque to the pane, so the path carries them base64url-encoded rather than relying on their format.
    private static readonly PaneDetailRoute[] Routes =
    [
        new("threads/{threadKey}", PaneRouteParameter.Create<string>("threadKey", TryDecodeThreadKey,
            (destination, key) => destination with { ItemId = key },
            destination => destination.ItemId is { Length: > 0 and <= MaxThreadKeyLength } key ? EncodeThreadKey(key) : null))
    ];

    public override string Id => PaneId;
    public override string Title => "Messages";
    public override string Icon => "❝";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IInboxChangesFeature>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public AccountSetupIntent AccountSetup => new(ConnectedAccountAccess.MailRead,
        "Read-only mail access lets Taylor OS show recent conversations from your synced Inbox.", "Open Messages");

    /// <summary>The Messages pane with one conversation selected.</summary>
    public static PaneDestination Thread(string key) => new(PaneId, ItemId: key);

    private static string EncodeThreadKey(string key) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(key));

    private static bool TryDecodeThreadKey(string segment, out string key)
    {
        key = "";
        if (segment.Length > Base64Url.GetEncodedLength(MaxThreadKeyLength * 3) || !Base64Url.IsValid(segment, out var length))
            return false;

        var bytes = new byte[length];
        if (!Base64Url.TryDecodeFromChars(segment, bytes, out var written))
            return false;
        try
        {
            key = StrictUtf8.GetString(bytes, 0, written);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        // Only the canonical encoding of a key matches, so each conversation has one path.
        return key.Length is > 0 and <= MaxThreadKeyLength && EncodeThreadKey(key) == segment;
    }
}
