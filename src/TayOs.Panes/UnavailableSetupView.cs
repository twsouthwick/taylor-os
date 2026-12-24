using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes;

public abstract class UnavailableSetupView(IPaneView reader, string title, PaneDetailRoute setupRoute)
    : ControlPaneView<UnavailableSetupTab>, IPaneView
{
    public override string Id => reader.Id;
    public override string Title => title;
    public override string Icon => reader.Icon;
    public string RouteSegment => reader.RouteSegment;
    public PaneGroup Group => PaneGroup.RouteOnly;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } = [setupRoute];
}

public sealed class UnavailableSetupTab : ControlPane
{
    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return PaneControl.For<PaneSetupHeader, string>("setup-header", PaneRegion.Intro, Title);
        yield return new PaneStateControl("setup-unavailable", PaneRegion.Main, PaneStateKind.Notice,
            "This integration isn't enabled on this Taylor OS server.");
    }
}
