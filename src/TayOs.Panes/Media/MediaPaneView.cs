using TayOs.Accounts;
using TayOs.Media;
using TayOs.Services;

namespace TayOs.Components.Panes.Media;

/// <summary>The read-only Media pane: continue watching and recently added titles per library.</summary>
public sealed class MediaPaneView : ControlPaneView<MediaTab>, IPaneView
{
    public const string PaneId = "media";

    public override string Id => PaneId;
    public override string Title => "Media";
    public override string Icon => "▶";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IMediaLibraryReader>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public AccountSetupIntent AccountSetup => new(MediaAccountAccess.Read,
        "Read-only Media access lets Taylor OS show what you're watching and what's new without controlling playback.",
        "Open Media");

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<MediaTodayCard>("media-today", PaneRegion.Side)];
}
