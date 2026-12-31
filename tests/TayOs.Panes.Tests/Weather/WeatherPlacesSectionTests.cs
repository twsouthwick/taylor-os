using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Services;
using TayOs.Weather;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherPlacesSectionTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ReaderVisibilityAndSettingsConfigurationRefreshTheKeyedWeatherPlaces(bool settings, bool saved)
    {
        // Arrange
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var entries = Substitute.For<IUserWeatherPlaces>();
        features.Set(entries);
        var place = Substitute.For<IWeatherPlace>();
        if (!saved)
            features.SetKeyed("1", place);
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (saved)
                features.SetKeyed("1", place);
            else
                features.RemoveKeyed<IWeatherPlace>("1");
            return Task.FromResult<IReadOnlyList<IWeatherPlace>>(saved ? [place] : []);
        });
        var failures = Substitute.For<IPaneFailures>();
        var requirement = settings ? new WeatherPlacesSection().ConfiguredWhen : new WeatherPaneView().Visibility.Requirement!;

        // Act
        var available = await requirement.ReadAsync(user, failures, NullLogger.Instance, default);

        // Assert
        Assert.Equal(saved, available);
        if (saved)
            Assert.Same(place, features.GetKeyed<IWeatherPlace>("1"));
        else
            Assert.Empty(features.GetAll<IWeatherPlace>());
    }

    [Fact]
    public void WeatherSetupLinksToAddingAPlaceInConnections()
    {
        // Arrange
        var section = new WeatherPlacesSection();
        var routes = CreateRoutes();
        var expected = routes.Href(ConnectionRoutes.Add(section.Id));

        // Act
        var actions = section.SetupActions;

        // Assert
        var setup = Assert.IsType<PaneButtonControl>(Assert.Single(actions));
        Assert.Equal(expected, setup.Button.Href);
    }

    [Theory]
    [InlineData("settings/weather/7", null, null, null)]
    [InlineData("settings/connections/weather/7", ConnectionRoutes.PaneId, WeatherPlacesSection.SectionId, "7")]
    [InlineData("weather/places/7", WeatherPaneView.PaneId, null, "7")]
    [InlineData("weather/setup", null, null, null)]
    public void WeatherSettingsAndReaderRoutesOpenDistinctSavedPlaceDestinations(string path, string? pane, string? account, string? item)
    {
        // Arrange
        var routes = CreateRoutes();
        var expected = pane is null ? null : new PaneDestination(pane, Account: account, ItemId: item);

        // Act
        var destination = routes.Match(path);

        // Assert
        Assert.Equal(expected, destination);
    }

    private static PaneRoutes CreateRoutes() => new([new WeatherPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView()]);
}
