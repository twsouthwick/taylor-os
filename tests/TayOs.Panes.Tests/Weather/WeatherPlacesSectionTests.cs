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
    [Fact]
    public async Task ReaderVisibilityAndSettingsConfigurationRefreshTheKeyedWeatherPlaces()
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var entries = Substitute.For<IUserWeatherPlaces>();
        features.Set(entries);
        var place = Substitute.For<IWeatherPlace>();
        var saved = true;
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (saved)
                features.SetKeyed("1", place);
            else
                features.RemoveKeyed<IWeatherPlace>("1");
            return Task.FromResult<IReadOnlyList<IWeatherPlace>>(saved ? [place] : []);
        });
        var failures = Substitute.For<IPaneFailures>();
        var reader = new WeatherPaneView().Visibility.Requirement!;
        var settings = new WeatherPlacesSection().ConfiguredWhen;

        Assert.Empty(features.GetAll<IWeatherPlace>());
        Assert.True(await reader.ReadAsync(user, failures, NullLogger.Instance, default));
        Assert.Same(place, features.GetKeyed<IWeatherPlace>("1"));
        Assert.True(await settings.ReadAsync(user, failures, NullLogger.Instance, default));

        saved = false;
        Assert.False(await settings.ReadAsync(user, failures, NullLogger.Instance, default));
        Assert.Empty(features.GetAll<IWeatherPlace>());
        Assert.False(await reader.ReadAsync(user, failures, NullLogger.Instance, default));
    }

    [Fact]
    public void WeatherSetupGoesToSettingsAndSavedPlaceLinksRemainDistinct()
    {
        var section = new WeatherPlacesSection();
        var routes = new PaneRoutes([new WeatherPaneView(), new SettingsPaneView([new TayOs.Components.Panes.Settings.ConnectionsSection(), section])]);
        var setup = Assert.IsType<PaneButtonControl>(Assert.Single(section.SetupActions));

        Assert.Equal(routes.Href(ConnectionRoutes.Add(section.Id)), setup.Button.Href);
        Assert.Null(routes.Match("settings/weather/7"));
        Assert.Equal(ConnectionRoutes.Item(section.Id, "7"), routes.Match("settings/connections/weather/7"));
        Assert.Equal(WeatherPaneView.Place(7), routes.Match("weather/places/7"));
        Assert.Null(routes.Match("weather/setup"));
    }
}
