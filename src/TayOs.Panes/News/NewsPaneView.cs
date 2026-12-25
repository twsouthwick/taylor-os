using TayOs.Feeds;
using TayOs.Services;

namespace TayOs.Components.Panes.News;

public sealed class NewsPaneView : ControlPaneView<NewsTab>, IPaneView
{
    internal const string PaneId = "news";

    public override string Id => PaneId;
    public override string Title => "News";
    public override string Icon => "▤";
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<IFeedSource>(RefreshFeedsAsync);
    public PaneDestination? SetupDestination => SettingsPaneView.Destination(NewsSourcesSection.SectionId);

    internal static Task RefreshFeedsAsync(ITayOsUser user, CancellationToken ct) => user.ReadFeedsAsync(ct);
}