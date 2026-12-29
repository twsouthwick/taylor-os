using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// The Newspaper page: its own saved layout of the same blocks Today places, in an editorial style. It's shown under the
/// same source rules as Today.
/// </summary>
public sealed class NewspaperPaneView(IEnumerable<ITodaySourceRequirement> sources) : ControlPaneView<NewspaperTab>, IPaneView
{
    public const string PaneId = "newspaper";

    public NewspaperPaneView() : this([])
    {
    }

    public override string Id => PaneId;
    public override string Title => "Newspaper";
    public override string Icon => "▤";
    public PaneVisibility Visibility { get; } = new(UserFeatureRequirement.Any(sources
        .Select<ITodaySourceRequirement, Func<ITayOsUser, CancellationToken, Task<bool>>>(static source => source.HasSourceAsync)));
}
