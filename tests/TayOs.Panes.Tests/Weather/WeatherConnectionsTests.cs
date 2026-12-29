using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes.Weather;
using TayOs.Weather;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherConnectionsTests
{
    [Fact]
    public async Task UsesOwnerPlaceOrderAndFlagsOnlyPausedForecasts()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = new TestCurrentUser(Guid.NewGuid(), services);
        var places = Substitute.For<IUserWeatherPlaces>();
        var settings = Substitute.For<IWeatherPlaces>();
        user.Features.Set(places);
        user.Features.Set(settings);
        var first = Substitute.For<IWeatherPlace>();
        first.Id.Returns(12);
        first.Name.Returns("Home");
        var second = Substitute.For<IWeatherPlace>();
        second.Id.Returns(4);
        second.Name.Returns("Office");
        places.ListAsync(CancellationToken.None).Returns([first, second]);
        settings.ListAsync(CancellationToken.None).Returns([
            new(new(4, "Bellevue", "WA", null, 47.6, -122.2), "Office", false),
            new(new(12, "Seattle", "WA", null, 47.6, -122.3), "Home", true) { ResumeRequired = true },
        ]);

        var rows = (await new WeatherConnections().ReadAsync(user, new([], null, default, default), CancellationToken.None)).Rows;

        Assert.Collection(rows,
            row =>
            {
                Assert.Equal("12", row.Id);
                Assert.Equal("Home", row.Title);
                Assert.Contains("Default", row.Subtitle);
                Assert.Equal("Forecast paused", row.Attention?.Label);
            },
            row =>
            {
                Assert.Equal("4", row.Id);
                Assert.Equal("Office", row.Title);
                Assert.Null(row.Attention);
            });
    }
}
