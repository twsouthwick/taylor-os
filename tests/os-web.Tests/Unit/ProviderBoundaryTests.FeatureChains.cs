using System.Reflection;
using TayOs.Models;
using TayOs.Panes.Tests;
using TayOs.Plugins;
using TayOs.ServiceDefaults;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

public sealed partial class ProviderBoundaryTests
{
    [Fact]
    public void RetiredFeatureBindingApisDoNotReturn()
    {
        // Arrange
        var retired = new HashSet<string>(StringComparer.Ordinal)
        {
            "BindFeatures", "AccountBinding", "FeedBinding", "IAccountFeaturePolicy",
            "IUserFeatureContributor", "ITayOsUserBuilder", "IUserAccounts", "IUserFeeds",
            "IFeedSourceResolver", "IWeatherProvider", "IRadarProvider", "IAlertProvider",
        };
        const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static;

        // Act
        var violations = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes()).SelectMany(type =>
            type.GetMembers(declared).Prepend(type)
                .Where(member => retired.Contains(UnqualifiedMemberName(member.Name)))
                .Select(member => $"{type.Assembly.GetName().Name}: {type.FullName} ({member.Name})")).ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("IUserAccounts`1", "IUserAccounts")]
    [InlineData("TayOs.Services.IProvider`1.BindFeatures", "BindFeatures")]
    public void RetiredBindingNamesIgnoreQualificationAndGenericArity(string metadataName, string expected)
    {
        // Arrange

        // Act
        var name = UnqualifiedMemberName(metadataName);

        // Assert
        Assert.Equal(expected, name);
    }

    private static string UnqualifiedMemberName(string name)
    {
        var unqualified = name.AsSpan(name.LastIndexOf('.') + 1);
        var arity = unqualified.IndexOf('`');
        return (arity < 0 ? unqualified : unqualified[..arity]).ToString();
    }

    [Fact]
    public void ReadOnlyFeatureCollectionsAreReservedForProviderMetadata()
    {
        // Arrange
        // Metadata describes saved data without OAuth. It is not a feature host.
        var types = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes())
            .Where(type => Outermost(type) != typeof(AccountProviderMetadata) && type != typeof(ReadOnlyFeatureCollection)).ToArray();

        // Act
        var violations = types
            .SelectMany(PaneNamespaceBoundary.DependenciesOf)
            .Where(dependency => dependency.Target == typeof(ReadOnlyFeatureCollection))
            .Select(dependency => dependency.Via).Distinct().ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void SharedChainCodeCannotDispatchOnOwnedIds()
    {
        // Arrange
        var fixture = typeof(SharedChainFixture);

        // Act
        var violations = FindOwnershipViolations([new(null, [fixture])]);

        // Assert
        Assert.Equal(["\"IForecastFeature\"", "\"graph\"", "\"weather\""],
            violations.Select(violation => violation.Target).Order(StringComparer.Ordinal));
    }

    private sealed class SharedChainFixture : IFeatureChain<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public static int Read(string id) => id switch
        {
            "graph" => 1,
            "weather" => 2,
            "IForecastFeature" => 3,
            _ => 0,
        };
    }

    private static IEnumerable<Assembly> ProductionAssemblies() =>
        Platform.Concat(PlatformSurfaces.Keys)
            .Concat(ProviderEntryPoints.Concat(ModuleEntryPoints).Select(type => type.Assembly))
            .Append(typeof(DashboardHost).Assembly).Append(typeof(ServiceDefaultsExtensions).Assembly).Distinct();

    private static bool IsFeatureChainCode(Type type)
    {
        for (Type? current = type; current is not null; current = current.DeclaringType)
        {
            if (Implements(current, typeof(IFeatureProvider<>)) || Implements(current, typeof(IFeatureHost))
                || Implements(current, typeof(IFeatureChain<>)))
                return true;
        }
        return false;
    }
}
