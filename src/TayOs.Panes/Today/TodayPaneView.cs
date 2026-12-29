using TayOs.Services;

namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView(IEnumerable<ITodaySourceRequirement> sources) : ControlPaneView<TodayTab>, IPaneView, ITypedPageBlockSource
{
    public const string PaneId = "today";

    public TodayPaneView() : this([])
    {
    }

    public override string Id => PaneId;
    public override string Title => "Today";
    public override string Icon => "◷";
    public bool IsDefaultRoute => true;
    IEnumerable<TayOs.Pages.PageBlockInfo> ITypedPageBlockSource.PageBlocks => TodayBlockInfo.All;
    public PaneVisibility Visibility { get; } = new(UserFeatureRequirement.Any(sources
        .Select<ITodaySourceRequirement, Func<ITayOsUser, CancellationToken, Task<bool>>>(static source => source.HasSourceAsync)));
}
