using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Components.Panes.Weather;

namespace TayOs.Services.Weather;

internal interface IAlertProvider
{
    Task<AlertReport> ReadAlertsAsync(double latitude, double longitude, CancellationToken ct);
}

/// <summary>Active official alerts for a point from the National Weather Service API, fetched server-side.</summary>
internal sealed class NwsAlertProvider(IHttpClientFactory clients, TimeProvider clock, ILogger<NwsAlertProvider> logger)
    : IAlertProvider
{
    internal const string AlertsClient = "weather-alerts";
    internal const int MaxAlerts = 20;
    internal const string DefaultUserAgent = "TayOs (+https://github.com/twsouthwick/taylor-os)";
    internal static readonly Uri DefaultIssuerLink = new("https://www.weather.gov/");

    public async Task<AlertReport> ReadAlertsAsync(double latitude, double longitude, CancellationToken ct)
    {
        // Alert zones are counties or forecast zones, so about 1 km of precision is ample and sends no more than needed.
        var point = FormattableString.Invariant($"{Math.Round(latitude, 2):0.##},{Math.Round(longitude, 2):0.##}");
        var path = QueryHelpers.AddQueryString("alerts/active", new Dictionary<string, string?>
        {
            ["point"] = point,
            ["status"] = "actual",
            ["message_type"] = "alert,update",
        });

        using var client = clients.CreateClient(AlertsClient);
        try
        {
            using var response = await client.GetAsync(path, ct);
            if (response.StatusCode == HttpStatusCode.BadRequest && await IsOutOfBoundsAsync(response, ct))
                return AlertReport.NotCovered(clock.GetUtcNow());
            response.EnsureSuccessStatusCode();

            var reply = await response.Content.ReadFromJsonAsync<AlertCollection>(ct)
                ?? throw new InvalidDataException("Missing alerts.");
            if (reply.Features is null)
                throw new InvalidDataException("The alerts response has no features.");

            var now = clock.GetUtcNow();
            var alerts = reply.Features.Select(feature => Parse(feature.Properties)).OfType<WeatherAlert>()
                .Where(alert => alert.IsActive(now))
                .DistinctBy(alert => alert.Id)
                .OrderByDescending(alert => alert.Severity)
                .ThenBy(alert => alert.Expires ?? DateTimeOffset.MaxValue)
                .Take(MaxAlerts).ToArray();
            return new(now, AlertCoverage.Covered, alerts);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("NWS alerts failed ({FailureType}, status {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            throw new AlertsUnavailableException();
        }
    }

    /// <summary>The API rejects points outside its coverage as an out-of-bounds parameter.</summary>
    private static async Task<bool> IsOutOfBoundsAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<Problem>(ct);
            return problem?.Detail?.Contains("out of bounds", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static WeatherAlert? Parse(AlertProperties? alert)
    {
        if (alert is not { Id.Length: > 0, Event.Length: > 0 }
            || !string.Equals(alert.Status, "Actual", StringComparison.OrdinalIgnoreCase)
            || string.Equals(alert.MessageType, "Cancel", StringComparison.OrdinalIgnoreCase))
            return null;

        var severity = Enum.TryParse<AlertSeverity>(alert.Severity, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed) ? parsed : AlertSeverity.Unknown;
        var headline = alert.Parameters?.NwsHeadline?.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? alert.Headline;
        return new(alert.Id, Clean(alert.Event)!, severity, Clean(headline), Clean(alert.AreaDesc),
            alert.Effective ?? alert.Onset, alert.Expires, alert.Ends,
            Clean(alert.SenderName) ?? "National Weather Service", IssuerLink(alert.Web),
            Clean(alert.Description), Clean(alert.Instruction));
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>The agency page from the alert, upgraded to HTTPS on NOAA hosts. Anything else links to weather.gov.</summary>
    internal static Uri IssuerLink(string? web)
    {
        if (!Uri.TryCreate(web, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(link.UserInfo))
            return DefaultIssuerLink;
        if (link.Scheme == Uri.UriSchemeHttps) return link;

        var host = link.IdnHost;
        var noaa = host is "weather.gov" or "noaa.gov" || host.EndsWith(".weather.gov", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".noaa.gov", StringComparison.OrdinalIgnoreCase);
        return noaa ? new UriBuilder(link) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri : DefaultIssuerLink;
    }

    private sealed record AlertCollection(AlertFeature[]? Features);

    private sealed record AlertFeature(AlertProperties? Properties);

    private sealed record AlertProperties(
        string? Id, string? Event, string? Severity, string? Headline, string? AreaDesc, string? Status, string? MessageType,
        DateTimeOffset? Effective, DateTimeOffset? Onset, DateTimeOffset? Expires, DateTimeOffset? Ends,
        string? SenderName, string? Web, string? Description, string? Instruction, AlertParameters? Parameters);

    private sealed record AlertParameters([property: JsonPropertyName("NWSheadline")] string[]? NwsHeadline);

    private sealed record Problem(string? Detail);
}
