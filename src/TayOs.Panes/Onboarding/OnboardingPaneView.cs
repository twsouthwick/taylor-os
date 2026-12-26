namespace TayOs.Components.Panes.Onboarding;

public sealed class OnboardingPaneView : ControlPaneView<OnboardingTab>, IPaneView
{
    public override string Id => "get-started";
    public override string Title => "Get started";
    public override string Icon => "✦";
    public bool IsSetupLanding => true;
}
