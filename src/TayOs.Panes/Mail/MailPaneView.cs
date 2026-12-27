using System.Buffers.Text;
using System.Text;
using TayOs.Accounts;
using TayOs.Mail;
using TayOs.Services;

namespace TayOs.Components.Panes.Mail;

public sealed class MailPaneView : ControlPaneView<MailTab>, IPaneView
{
    public const string PaneId = "mail";
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    // The message key is the provider's message ID as unpadded base64url, so IDs with path separators stay one segment.
    // A plain message link opens in the Inbox tab; the same message under analysis/ opens in its triage folder. The
    // Analysis tab and its briefing, with or without a mailbox, have their own paths too.
    private static readonly PaneDetailRoute[] Routes =
    [
        new("accounts/{accountAlias}/messages/{messageKey}", AccountAlias(), MessageKey()),
        new("{tab}", Section("tab", PaneDestination.MailAnalysis)),
        new("{tab}/accounts/{accountAlias}/messages/{messageKey}", Section("tab", PaneDestination.MailAnalysis), AccountAlias(), MessageKey()),
        new("analysis/{view}", Section("view", PaneDestination.MailBriefingSection)),
        new("analysis/{view}/accounts/{accountAlias}", Section("view", PaneDestination.MailBriefingSection), AccountAlias()),
    ];

    public override string Id => PaneId;
    public override string Title => "Mail";
    public override string Icon => "✉";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IInboxChangesFeature>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public AccountSetupIntent AccountSetup => new(ConnectedAccountAccess.MailRead,
        "Read-only mail access lets Taylor OS sync your Inbox without moving messages.", "Open Mail");

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<InboxDigestCard>("inbox-digest", PaneRegion.Side)];

    // Binds one section by its own name; the Inbox tab is the pane's own path.
    private static PaneRouteParameter Section(string name, string section) => PaneRouteParameter.Create<string>(name,
        (string segment, out string value) => { value = section; return segment == section; },
        (destination, value) => destination with { Section = value },
        destination => destination.Section == section ? section : null);

    // Aliases outside the safe segment characters, such as sample:test-provider, are encoded so every mailbox has a path.
    private static PaneRouteParameter AccountAlias() => PaneRouteParameter.Text("accountAlias",
        (destination, alias) => destination with { Account = alias },
        destination => destination.Account);

    private static PaneRouteParameter MessageKey() => PaneRouteParameter.Create<string>("messageKey", TryDecodeMessageKey,
        (destination, id) => destination with { ItemId = id },
        destination => destination.ItemId is { Length: > 0 } id ? Base64Url.EncodeToString(Encoding.UTF8.GetBytes(id)) : null);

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
