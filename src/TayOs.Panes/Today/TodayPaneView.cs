using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView : ControlPaneView<TodayTab>, IPaneView
{
    public const string PaneId = "today";

    public TodayPaneView() : this([])
    {
    }

    // Today only has something to show once the owner has configured a source that a registered Settings section supplies.
    [ActivatorUtilitiesConstructor]
    public TodayPaneView(IEnumerable<ISettingsSection> sections)
    {
        Visibility = SettingsSections.AnyConfigured(sections) is { } configured ? new(configured) : PaneVisibility.Always;
    }

    public override string Id => PaneId;
    public override string Title => "Today";
    public override string Icon => "◷";
    public bool IsDefaultRoute => true;
    public PaneVisibility Visibility { get; }
}
