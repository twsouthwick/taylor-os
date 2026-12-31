using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiResortsSectionTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task TheSourceAndPaneRequirementsReflectTheRefreshedSavedResorts(bool checkPaneVisibility, bool saved)
    {
        // Arrange
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var entries = Substitute.For<IUserSkiResorts>();
        features.Set(entries);
        var resort = Substitute.For<ISkiResort>();
        if (!saved)
            features.SetKeyed("1", resort);
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (saved)
                features.SetKeyed("1", resort);
            else
                features.RemoveKeyed<ISkiResort>("1");
            return Task.FromResult<IReadOnlyList<ISkiResort>>(saved ? [resort] : []);
        });
        var failures = Substitute.For<IPaneFailures>();
        var requirement = checkPaneVisibility ? new SkiPaneView().Visibility.Requirement! : new SkiResortsSection().ConfiguredWhen;

        // Act
        var initialResorts = features.GetAll<ISkiResort>().ToArray();
        var met = await requirement.ReadAsync(user, failures, NullLogger.Instance, default);

        // Assert
        if (saved)
            Assert.Empty(initialResorts);
        Assert.Equal(saved, met);
    }
}
