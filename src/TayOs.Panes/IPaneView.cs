using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes;

public interface IPaneView
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    PaneGroup Group => PaneGroup.Main;
    string? TabGroup => null;
    string RouteSegment => Id;
    bool IsDefaultRoute => false;
    IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    bool ShowsWorkQueue => false;
    Type ControlPaneType { get; }

    /// <summary>Optional read-access guidance for this pane's account setup link.</summary>
    AccountSetupIntent? AccountSetup => null;

    /// <summary>Controls this pane contributes to Today, in declaration order.</summary>
    IEnumerable<PaneControl> TodayControls => [];

    static virtual void RegisterServices(IServiceCollection services) { }
    static virtual bool ShouldRegister(IServiceCollection services) => true;
}
