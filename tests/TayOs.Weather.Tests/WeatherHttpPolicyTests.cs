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
        using var client = Clients(new()).CreateClient(name);

        Assert.Equal(new Uri(address), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(10), client.Timeout);
        Assert.Equal(maxResponseSize, client.MaxResponseContentBufferSize);
    }

    [Fact]
    public void AlertsIdentifyTheDeploymentAndAcceptGeoJson()
    {
        using var standard = Clients(new()).CreateClient("weather-alerts");
        using var custom = Clients(new() { ["Weather:AlertsUserAgent"] = "Example (+ops@example.test)" }).CreateClient("weather-alerts");

        Assert.Equal("TayOs (+https://github.com/twsouthwick/taylor-os)", standard.DefaultRequestHeaders.UserAgent.ToString());
        Assert.Equal("Example (+ops@example.test)", custom.DefaultRequestHeaders.UserAgent.ToString());
        Assert.Equal("application/geo+json", custom.DefaultRequestHeaders.Accept.ToString());
        using var forecast = Clients(new()).CreateClient("weather-forecast");
        Assert.Empty(forecast.DefaultRequestHeaders);
    }

    [Fact]
    public void EndpointsMustBeHttps()
    {
        var clients = Clients(new() { ["Weather:ForecastUrl"] = "http://forecast.example.test/" });

        Assert.Equal("Weather:ForecastUrl must be an absolute HTTPS URL.",
            Assert.Throws<InvalidOperationException>(() => clients.CreateClient("weather-forecast")).Message);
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
