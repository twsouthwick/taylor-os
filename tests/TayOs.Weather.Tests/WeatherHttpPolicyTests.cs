using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
using TayOs.Provider.Noaa;
using TayOs.Provider.OpenMeteo;
using Xunit;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class WeatherHttpPolicyTests
{
    [Theory]
    [InlineData("weather-geocoding", "https://geocoding.example.test/", 128 * 1024)]
    [InlineData("weather-forecast", "https://forecast.example.test/", 128 * 1024)]
    [InlineData("weather-radar", "https://radar.example.test/", 2 * 1024 * 1024)]
    [InlineData("weather-alerts", "https://alerts.example.test/", 1024 * 1024)]
    public void ProviderClientsUseTheirConfiguredHttpsEndpointAndLimits(string name, string address, int maxResponseSize)
    {
        // Arrange
        var clients = Clients(new());

        // Act
        using var client = clients.CreateClient(name);

        // Assert
        Assert.Equal(new Uri(address), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(10), client.Timeout);
        Assert.Equal(maxResponseSize, client.MaxResponseContentBufferSize);
    }

    [Theory]
    [InlineData(null, "TayOs (+https://github.com/twsouthwick/taylor-os)")]
    [InlineData("Example (+ops@example.test)", "Example (+ops@example.test)")]
    public void AlertRequestsIdentifyTheDeployment(string? configured, string expected)
    {
        // Arrange
        var clients = Clients(new() { ["Weather:AlertsUserAgent"] = configured });

        // Act
        using var alerts = clients.CreateClient("weather-alerts");

        // Assert
        Assert.Equal(expected, alerts.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public void AlertRequestsAcceptGeoJson()
    {
        // Arrange
        var clients = Clients(new() { ["Weather:AlertsUserAgent"] = "Example (+ops@example.test)" });

        // Act
        using var alerts = clients.CreateClient("weather-alerts");

        // Assert
        Assert.Equal("application/geo+json", alerts.DefaultRequestHeaders.Accept.ToString());
    }

    [Fact]
    public void ForecastRequestsSendNoDefaultHeaders()
    {
        // Arrange
        var clients = Clients(new());

        // Act
        using var forecast = clients.CreateClient("weather-forecast");

        // Assert
        Assert.Empty(forecast.DefaultRequestHeaders);
    }

    [Fact]
    public void EndpointsMustBeHttps()
    {
        // Arrange
        var clients = Clients(new() { ["Weather:ForecastUrl"] = "http://forecast.example.test/" });

        // Act
        var failure = Assert.Throws<InvalidOperationException>(() => clients.CreateClient("weather-forecast"));

        // Assert
        Assert.Equal("Weather:ForecastUrl must be an absolute HTTPS URL.", failure.Message);
    }

    private static IHttpClientFactory Clients(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Weather:GeocodingUrl"] = "https://geocoding.example.test/",
            ["Weather:ForecastUrl"] = "https://forecast.example.test/",
            ["Weather:RadarUrl"] = "https://radar.example.test/",
            ["Weather:AlertsUrl"] = "https://alerts.example.test/",
        });
        builder.Configuration.AddInMemoryCollection(settings);
        // Registering twice must not apply the policy twice.
        builder.TayOs.AddWeather().AddOpenMeteo().AddNoaa().AddOpenMeteo().AddNoaa();
        return builder.Services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }
}
