using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using TayOs.Provider.Noaa;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class NwsAlertProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadsActiveAlertsMostSevereFirstWithRoundedCoordinatesOnly()
    {
        // Arrange
        var clients = new FakeClients(HttpStatusCode.OK, Features(
            Alert("minor", "Minor", expires: Now.AddHours(1)),
            Alert("extreme", "Extreme", expires: Now.AddHours(2), headline: "Blizzard Warning issued", nwsHeadline: "BLIZZARD CONDITIONS",
                web: "http://www.weather.gov"),
            Alert("expired", "Severe", expires: Now.AddMinutes(-1)),
            Alert("ended", "Severe", expires: Now.AddHours(1), ends: Now),
            Alert("cancelled", "Severe", expires: Now.AddHours(1), messageType: "Cancel"),
            Alert("test", "Severe", expires: Now.AddHours(1), status: "Test"),
            Alert("odd", "Catastrophic", expires: null, web: "javascript:alert(1)")));

        var provider = Provider(clients);

        // Act
        var report = await provider.ReadAlertsAsync(45.5234, -122.6812, default);

        // Assert
        Assert.Equal(AlertCoverage.Covered, report.Coverage);
        Assert.Equal(Now, report.RetrievedAt);
        Assert.Equal(["extreme", "minor", "odd"], report.Alerts.Select(alert => alert.Id));
        var extreme = report.Alerts[0];
        Assert.Equal(AlertSeverity.Extreme, extreme.Severity);
        Assert.Equal("BLIZZARD CONDITIONS", extreme.Headline);
        Assert.Equal(Now.AddHours(2), extreme.Expires);
        Assert.Equal("NWS Portland OR", extreme.Issuer);
        Assert.Equal(new Uri("https://www.weather.gov/"), extreme.IssuerLink);
        Assert.Equal(AlertSeverity.Unknown, report.Alerts[2].Severity);
        Assert.Null(report.Alerts[2].Expires);
        Assert.Equal(new Uri("https://www.weather.gov/"), report.Alerts[2].IssuerLink);
        var request = Assert.Single(clients.Requests);
        Assert.Equal("/alerts/active", request.AbsolutePath);
        var query = QueryHelpers.ParseQuery(request.Query);
        Assert.Equal("45.52,-122.68", query["point"]);
        Assert.Equal("actual", query["status"]);
        Assert.Equal("alert,update", query["message_type"]);
        Assert.DoesNotContain("45.5234", request.Query);
    }

    [Fact]
    public async Task KeepsEveryActiveAlert()
    {
        // Arrange
        var alerts = Enumerable.Range(0, 30).Select(i => Alert($"a{i}", "Minor", expires: Now.AddMinutes(10 + i))).ToArray();
        var provider = Provider(new(HttpStatusCode.OK, Features(alerts)));

        // Act
        var report = await provider.ReadAlertsAsync(40, -100, default);

        // Assert
        Assert.Equal(30, report.Alerts.Count);
    }

    [Fact]
    public async Task ValidEmptyResultIsCoveredWithNoAlerts()
    {
        // Arrange
        var provider = Provider(new(HttpStatusCode.OK, Features()));

        // Act
        var report = await provider.ReadAlertsAsync(40, -100, default);

        // Assert
        Assert.Equal(AlertCoverage.Covered, report.Coverage);
        Assert.Empty(report.Alerts);
    }

    [Fact]
    public async Task OutOfBoundsPointIsNotCovered()
    {
        // Arrange
        var provider = Provider(new(HttpStatusCode.BadRequest,
            """{"title":"Invalid Parameter","status":400,"detail":"Parameter \"point\" is invalid: out of bounds"}"""));

        // Act
        var report = await provider.ReadAlertsAsync(49.9, -97.14, default);

        // Assert
        Assert.Equal(AlertCoverage.NotCovered, report.Coverage);
        Assert.Empty(report.Alerts);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"detail":"Bad Request"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    [InlineData(HttpStatusCode.Forbidden, "<html>Access Denied</html>")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"type":"FeatureCollection"}""")]
    public async Task FeedFailuresAreUnavailable(HttpStatusCode status, string body)
    {
        // Arrange
        var provider = Provider(new(status, body));

        // Act & Assert
        await Assert.ThrowsAsync<AlertsUnavailableException>(() => provider.ReadAlertsAsync(40, -100, default));
    }

    [Theory]
    [InlineData("https://www.weather.gov/pqr/", "https://www.weather.gov/pqr/")]
    [InlineData("http://www.weather.gov", "https://www.weather.gov/")]
    [InlineData("http://alerts.noaa.gov/x", "https://alerts.noaa.gov/x")]
    [InlineData("http://example.com/", "https://www.weather.gov/")]
    [InlineData("ftp://www.weather.gov/", "https://www.weather.gov/")]
    [InlineData("https://user@example.com/", "https://www.weather.gov/")]
    [InlineData(null, "https://www.weather.gov/")]
    public async Task IssuerLinksAreHttpsAgencyPages(string? web, string expected)
    {
        // Arrange
        var provider = Provider(new(HttpStatusCode.OK, Features(Alert("a", "Minor", Now.AddHours(1), web: web))));

        // Act
        var report = await provider.ReadAlertsAsync(40, -100, default);

        // Assert
        Assert.Equal(new Uri(expected), Assert.Single(report.Alerts).IssuerLink);
    }

    private static TestWeather Provider(FakeClients clients) =>
        WeatherTestServices.Resolve(tayOs => tayOs.AddNoaa(), clients, new FakeTimeProvider(Now));

    private static string Features(params object[] properties) =>
        JsonSerializer.Serialize(new { type = "FeatureCollection", features = properties.Select(p => new { properties = p }) });

    private static object Alert(string id, string severity, DateTimeOffset? expires, DateTimeOffset? ends = null,
        string? headline = null, string? nwsHeadline = null, string status = "Actual", string messageType = "Alert",
        string? web = "https://www.weather.gov/pqr/") => new Dictionary<string, object?>
    {
        ["@id"] = $"https://api.weather.gov/alerts/{id}",
        ["id"] = id,
        ["event"] = $"{severity} Event",
        ["severity"] = severity,
        ["headline"] = headline,
        ["areaDesc"] = "Multnomah",
        ["status"] = status,
        ["messageType"] = messageType,
        ["effective"] = Now.AddHours(-1),
        ["expires"] = expires,
        ["ends"] = ends,
        ["senderName"] = "NWS Portland OR",
        ["web"] = web,
        ["description"] = "Snow.",
        ["instruction"] = null,
        ["parameters"] = nwsHeadline is null ? new Dictionary<string, string[]>() : new() { ["NWSheadline"] = [nwsHeadline] },
    };

    private sealed class FakeClients(HttpStatusCode status, string body) : IHttpClientFactory
    {
        public List<Uri> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("weather-alerts", name);
            return new(CreateFakeHandler(this)) { BaseAddress = new("https://alerts.example.test/") };
        }

        private static ScriptedHttpHandler CreateFakeHandler(FakeClients clients) => new((request, cancellationToken) =>
        {
            clients.Requests.Add(request.RequestUri!);
            Assert.Empty(request.Headers);
            return Task.FromResult(new HttpResponseMessage(clients._status)
            {
                Content = new StringContent(clients._body, Encoding.UTF8, "application/geo+json"),
            });
        });

        private readonly HttpStatusCode _status = status;
        private readonly string _body = body;
    }
}
