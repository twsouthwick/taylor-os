using System.Reflection;
using Microsoft.AspNetCore.Components.Rendering;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Home;
using TayOs.Components.Panes.Media;
using TayOs.Components.Panes.Photos;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Panes.Tests.BoundaryFixtures;
using TayOs.Panes.Tests.BoundaryFixtures.Alpha;
using TayOs.Panes.Tests.BoundaryFixtures.Beta;
using TayOs.Panes.Tests.BoundaryFixtures.Layout;
using Xunit;
using QueuePaneView = TayOs.Components.Panes.Workstreams.TasksPaneView;
using QueueTab = TayOs.Components.Panes.Workstreams.TasksTab;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneNamespaceBoundaryTests
{
    private const string PaneRoot = "TayOs.Components.Panes";
    private const string FixtureRoot = "TayOs.Panes.Tests.BoundaryFixtures";

    // Concrete panes. Other TayOs.Components.Panes namespaces, such as the root contracts and Layout, are shared.
    private static readonly IReadOnlySet<string> Panes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Today", "Calendar", "Tasks", "Home", "Media", "Photos", "Mail", "News", "Messages", "Workstreams", "Agents", "Accounts", "Weather", "Traffic", "Ski",
        "Settings", "Appearance", "Onboarding",
    };

    private static readonly IReadOnlySet<string> FixturePanes = new HashSet<string>(StringComparer.Ordinal) { "Alpha", "Beta" };

    // TayOs.Panes hosts the shared contracts and layout, plus the colocated panes.
    private static readonly Assembly[] PaneAssemblies =
    [
        typeof(IPaneView).Assembly,
    ];

    [Fact]
    public void PanesDoNotDependOnSiblingPaneNamespaces()
    {
        // Arrange

        // Act
        var violations = PaneNamespaceBoundary.FindViolations(PaneAssemblies, PaneRoot, Panes);

        // Assert
        Assert.True(violations.Count == 0,
            "Panes may use shared TayOs.Components.Panes contracts and layout, Core and the framework, but not another pane's namespace:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void EveryScannedPaneLibraryContributesItsPaneNamespace()
    {
        // Arrange
        var types = PaneAssemblies.SelectMany(assembly => assembly.GetTypes());

        // Act
        var panes = types
            .Select(type => PaneNamespaceBoundary.PaneOf(type, PaneRoot, Panes))
            .OfType<string>()
            .ToHashSet();

        // Assert
        Assert.Superset(Panes.ToHashSet(StringComparer.Ordinal), panes);
    }

    [Theory]
    [InlineData("Accounts", typeof(AccountsSection), typeof(AccountsTab))]
    [InlineData("Agents", typeof(AgentsPaneView), typeof(AgentsTab))]
    [InlineData("Appearance", typeof(AppearanceSection), typeof(AppearanceSettingsTab))]
    [InlineData("Calendar", typeof(CalendarPaneView), typeof(CalendarTab))]
    [InlineData("Home", typeof(HomePaneView), typeof(HomeTab))]
    [InlineData("Home", typeof(HomeDevicesPaneView), typeof(HomeDevicesTab))]
    [InlineData("Media", typeof(MediaPaneView), typeof(MediaTab))]
    [InlineData("Mail", typeof(MailPaneView), typeof(MailTab))]
    [InlineData("Messages", typeof(MessagesPaneView), typeof(MessagesTab))]
    [InlineData("News", typeof(NewsPaneView), typeof(NewsTab))]
    [InlineData("News", typeof(NewsSourcesSection), typeof(NewsSourcesSettingsTab))]
    [InlineData("Onboarding", typeof(OnboardingPaneView), typeof(OnboardingTab))]
    [InlineData("Photos", typeof(PhotosPaneView), typeof(PhotosTab))]
    [InlineData("Settings", typeof(SettingsPaneView), typeof(SettingsTab))]
    [InlineData("Settings", typeof(ConnectionsPaneView), typeof(ConnectionsTab))]
    [InlineData("Ski", typeof(SkiPaneView), typeof(SkiTab))]
    [InlineData("Ski", typeof(SkiResortsSection), typeof(SkiResortsSettingsTab))]
    [InlineData("Tasks", typeof(TasksPaneView), typeof(TasksTab))]
    [InlineData("Today", typeof(TodayPaneView), typeof(TodayTab))]
    [InlineData("Today", typeof(NewspaperPaneView), typeof(NewspaperTab))]
    [InlineData("Today", typeof(CustomPagePaneView), typeof(CustomPageTab))]
    [InlineData("Today", typeof(PagesPaneView), typeof(CustomPagesSettingsTab))]
    [InlineData("Traffic", typeof(TrafficCamerasSection), typeof(TrafficCamerasSettingsTab))]
    [InlineData("Traffic", typeof(TrafficPaneView), typeof(TrafficTab))]
    [InlineData("Weather", typeof(WeatherPaneView), typeof(WeatherTab))]
    [InlineData("Weather", typeof(WeatherPlacesSection), typeof(WeatherPlacesSettingsTab))]
    [InlineData("Workstreams", typeof(QueuePaneView), typeof(QueueTab))]
    public void ColocatedPanesAreScannedFromTheSharedPaneAssembly(string pane, Type descriptor, Type component)
    {
        // Arrange
        var shared = typeof(IPaneView).Assembly;

        // Act
        var owner = PaneNamespaceBoundary.PaneOf(component, PaneRoot, Panes);

        // Assert
        Assert.Same(shared, descriptor.Assembly);
        Assert.Same(shared, component.Assembly);
        Assert.Equal(pane, owner);
    }

    [Fact]
    public void GeneratedRazorRenderCodeAndInjectedSharedInputsAreScanned()
    {
        // Arrange
        Type[] scanned = [typeof(MessageList), typeof(TodayPagePane)];

        // Act
        var dependencies = scanned.Select(type => PaneNamespaceBoundary.DependenciesOf(type).ToArray()).ToArray();

        // Assert
        Assert.Contains(dependencies[0], dependency =>
            dependency.Target == typeof(RenderTreeBuilder) && dependency.Via.EndsWith(".BuildRenderTree body", StringComparison.Ordinal));
        Assert.Contains(dependencies[1], dependency => dependency.Target == typeof(ICalendarPaneSource));
        Assert.Null(PaneNamespaceBoundary.PaneOf(typeof(ICalendarPaneSource), PaneRoot, Panes));
    }

    [Fact]
    public void ForbiddenSiblingEdgesAreReportedWithSourceAndTarget()
    {
        // Arrange
        string?[] bodyOnlySources = [typeof(AlphaRendersBetaComponent).FullName, typeof(AlphaUsesBetaInLambda).FullName];

        // Act
        var violations = PaneNamespaceBoundary.FindViolations([typeof(AlphaUsesBetaInLambda).Assembly], FixtureRoot, FixturePanes)
            .Where(violation => bodyOnlySources.Contains(violation.Source))
            .ToArray();

        // Assert
        Assert.Equal(
            [
                ("Alpha", typeof(AlphaRendersBetaComponent).FullName, "Beta", typeof(BetaComponent).FullName),
                ("Alpha", typeof(AlphaUsesBetaInLambda).FullName, "Beta", typeof(BetaCounter).FullName),
            ],
            violations
                .Select(violation => (violation.SourcePane, (string?)violation.Source, violation.TargetPane, (string?)violation.Target))
                .Distinct()
                .Order()
                .ToArray());

        // Both edges exist only inside method bodies: a lambda's compiler-generated closure and an OpenComponent<T>
        // call shaped like Razor's generated BuildRenderTree.
        Assert.All(violations, violation => Assert.EndsWith(" body", violation.Via));
        Assert.Contains(violations, violation => violation.Target == typeof(BetaCounter).FullName
            && violation.Via.StartsWith(typeof(AlphaUsesBetaInLambda).FullName + "+", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.ToString().StartsWith(
            $"Alpha: {typeof(AlphaRendersBetaComponent).FullName} -> Beta: {typeof(BetaComponent).FullName} (via ",
            StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(AlphaNamesBetaInAttributeArray), typeof(BetaArrayTarget), " attribute")]
    [InlineData(typeof(AlphaAttributesEventWithBeta), typeof(BetaEventAttribute), ".Changed")]
    [InlineData(typeof(AlphaCatchesBetaException), typeof(BetaException), ".Run catch")]
    public void SiblingEdgesOutsideSignaturesAndIlTokensAreReported(Type source, Type target, string viaSuffix)
    {
        // Arrange

        // Act
        var violations = PaneNamespaceBoundary.FindViolations([source.Assembly], FixtureRoot, FixturePanes)
            .Where(violation => violation.Source == source.FullName)
            .ToArray();

        // Assert
        var violation = Assert.Single(violations);
        Assert.Equal(("Alpha", "Beta", target.FullName), (violation.SourcePane, violation.TargetPane, violation.Target));
        Assert.EndsWith(viaSuffix, violation.Via, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedLayoutSameAndFrameworkEdgesAreAllowed()
    {
        // Arrange
        var alpha = PaneNamespaceBoundary.DependenciesOf(typeof(AlphaUsesSharedContracts)).ToArray();
        var beta = PaneNamespaceBoundary.DependenciesOf(typeof(BetaComponent)).ToArray();

        // Act
        var violations = PaneNamespaceBoundary.FindViolations([typeof(AlphaUsesSharedContracts).Assembly], FixtureRoot, FixturePanes);

        // Assert
        Assert.Contains(alpha, dependency => dependency.Target == typeof(SharedFixtureContract));
        Assert.Contains(alpha, dependency => dependency.Target == typeof(AlphaHelper));
        Assert.Contains(alpha, dependency => dependency.Target == typeof(FixtureLayout));
        Assert.Contains(beta, dependency => dependency.Target == typeof(FixtureLayout));
        Assert.Null(PaneNamespaceBoundary.PaneOf(typeof(FixtureLayout), FixtureRoot, FixturePanes));
        Assert.Null(PaneNamespaceBoundary.PaneOf(typeof(SharedFixtureContract), FixtureRoot, FixturePanes));
        Assert.DoesNotContain(
            violations,
            violation => violation.Source == typeof(AlphaUsesSharedContracts).FullName || violation.SourcePane == "Beta");
    }
}
