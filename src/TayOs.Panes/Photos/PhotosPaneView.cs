using TayOs.Accounts;
using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Components.Panes.Photos;

/// <summary>The read-only Photos pane: the owner's albums and recent photos, read on demand.</summary>
public sealed class PhotosPaneView : ControlPaneView<PhotosTab>, IPaneView
{
    public const string PaneId = "photos";

    public override string Id => PaneId;
    public override string Title => "Photos";
    public override string Icon => "🖼";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IConnectedAccount, IPhotoLibraryFeature>(
        static (user, ct) => user.ReadAccountsAsync(ct));
    public PaneDestination? SetupDestination => AccountSetupLinks.AccountsDestination;
    public AccountSetupIntent AccountSetup => new(PhotosAccountAccess.Read,
        "Read-only Photos access lets Taylor OS show your albums and recent photos without changing them.", "Open Photos");
}
