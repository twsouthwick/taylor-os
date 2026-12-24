using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes.News;

public sealed class NewsPaneView : ControlPaneView<NewsTab>, IPaneView
{
    internal const string PaneId = "news";
    internal const string SetupTitle = "Follow news sources";
    private const string SetupSection = "setup";
    public static PaneDestination Setup { get; } = new(PaneId, Section: SetupSection);
    internal static PaneDetailRoute SetupRoute { get; } = PaneDetailRoute.ForSection(SetupSection);

    public override string Id => PaneId;
    public override string Title => "News";
    public override string Icon => "▤";
    public IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } = [SetupRoute];

    public static void RegisterServices(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodaySetupSource, NewsTodaySetup>());
}

public sealed class NewsSetupUnavailableView() : UnavailableSetupView(new NewsPaneView(),
    NewsPaneView.SetupTitle, NewsPaneView.SetupRoute);