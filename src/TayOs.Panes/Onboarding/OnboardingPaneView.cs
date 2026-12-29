using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes.Onboarding;

public sealed class OnboardingPaneView : ControlPaneView<OnboardingTab>, IPaneView
{
    public OnboardingPaneView() : this([])
    {
    }

    // Get started leaves once any Settings section reports a saved source.
    [ActivatorUtilitiesConstructor]
    public OnboardingPaneView(IEnumerable<ISettingsSection> sections) =>
        Visibility = SettingsSections.AnyConfigured(sections) is { } configured
            ? PaneVisibility.UntilUserHas(configured)
            : PaneVisibility.Always;

    public override string Id => "get-started";
    public override string Title => "Get started";
    public override string Icon => "✦";
    public bool IsSetupLanding => true;
    public PaneVisibility Visibility { get; }

    // Where the root path and stale Get started links go once it's hidden and the default pane isn't available.
    public PaneDestination SetupDestination => new(SettingsPaneView.PaneId);
}
