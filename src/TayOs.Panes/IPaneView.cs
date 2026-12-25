using Microsoft.AspNetCore.Components;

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

    /// <summary>Opens at the root path instead of the default pane when the default pane is hidden for the owner.</summary>
    bool IsSetupLanding => false;
    bool HasRootRoute => Group != PaneGroup.RouteOnly;
    PaneDestination LandingDestination => new(Id);
    IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    bool ShowsWorkQueue => false;
    PaneVisibility Visibility => PaneVisibility.Always;

    /// <summary>Where the owner adds what this pane reads; linked from the pane's route while it's hidden.</summary>
    PaneDestination? SetupDestination => null;
    RenderFragment<PaneViewContext> Content { get; }

    /// <summary>Optional read-access guidance for this pane's account setup link.</summary>
    AccountSetupIntent? AccountSetup => null;

    /// <summary>Controls this pane contributes to Today, in declaration order.</summary>
    IEnumerable<PaneControl> TodayControls => [];
}
