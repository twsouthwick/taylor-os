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
        var configured = sections.Select(section => section.ConfiguredWhen).ToArray();
        Visibility = configured.Length == 0
            ? PaneVisibility.Always
            : new(configured.Aggregate((left, right) => left.Or(right)));
    }

    public override string Id => PaneId;
    public override string Title => "Today";
    public override string Icon => "◷";
    public bool IsDefaultRoute => true;
    public PaneVisibility Visibility { get; }
}
