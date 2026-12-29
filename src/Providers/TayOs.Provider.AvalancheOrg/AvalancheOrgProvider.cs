using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.AvalancheOrg;

internal sealed class AvalancheOrgProvider(IHttpClientFactory clients, TimeProvider clock, ILogger<AvalancheOrgProvider> logger)
{
    internal static IntegrationProvider Registration { get; } = new("avalanche-org", "Avalanche.org")
    {
        Description = "US backcountry avalanche danger for saved ski resorts",
        Capabilities = [typeof(IAvalancheDangerFeature)],
        RequiresSetup = true,
    };

    private static readonly Uri Map = new("https://api.avalanche.org/v2/public/products/map-layer");
    private static readonly AvalancheCredit Credit = new("Avalanche.org", new("https://avalanche.org/"));
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly AvalancheZoneCatalog<AvalancheDanger> _catalog = new(clock, logger, async ct =>
    {
        using var client = clients.CreateClient(Registration.Id);
        using var document = await AvalancheZoneTransport.FetchJsonAsync(client, Map, ct);
        return Parse(document, logger);
    });

    private static AvalancheZone<AvalancheDanger>[] Parse(JsonDocument document, ILogger logger)
    {
        var catalog = document.Deserialize<Collection>(Json);
        if (catalog is not { Type: "FeatureCollection", Features: { } features })
            throw new InvalidDataException("Expected an Avalanche.org GeoJSON feature collection.");

        List<AvalancheZone<AvalancheDanger>> zones = [];
        foreach (var feature in features)
        {
            try
            {
                if (feature?.Properties is not { Name.Length: > 0, Center.Length: > 0 } properties)
                    throw new InvalidDataException("The forecast zone or center is missing.");

                var forecast = ForecastLink(properties.Link) ?? ForecastLink(properties.CenterLink)
                    ?? throw new InvalidDataException("The forecast zone has no HTTPS link.");
                var start = ReadDate(properties.StartDate, properties.Timezone);
                var end = ReadDate(properties.EndDate, properties.Timezone);
                var level = properties is { OffSeason: false, DangerLevel: >= 1 and <= 5 }
                    && Enum.TryParse<AvalancheDangerLevel>(properties.Danger, ignoreCase: true, out var parsed)
                    && (int)parsed == properties.DangerLevel ? parsed : AvalancheDangerLevel.NoRating;
                var warning = properties.Warning is { Product.ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) };
                zones.Add(new(AvalancheZoneGeometry.Parse(feature.Geometry),
                    new(properties.Name, properties.Center, level, start, end, warning, forecast, Credit)));
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning("Skipping an invalid Avalanche.org zone: {Reason}", ex.Message);
            }
        }
        return [.. zones];
    }

    private static Uri? ForecastLink(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return null;
        // The feed still publishes a legacy HTTP URL for a center that serves the same forecast over HTTPS.
        if (uri is { Scheme: "http", IdnHost: "www.missoulaavalanche.org", IsDefaultPort: true })
            uri = new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
        return PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out _) ? uri : null;
    }

    private static DateTimeOffset? ReadDate(string? value, string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Length > 10 && (value.EndsWith('Z') || value.AsSpan(10).ContainsAny('+', '-'))
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset))
            return offset;
        if (!DateTime.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || timeZone is null || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            || zone.IsInvalidTime(local))
            throw new InvalidDataException("The forecast date or time zone is invalid.");

        // On a fall-back transition use the earlier instant so an ambiguous expiration is never extended.
        var utcOffset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, utcOffset);
    }

    internal sealed class Link(AvalancheOrgProvider provider) : IFeatureProvider<ISkiResortFeatureContext>
    {
        public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resort = context.Host;
            // A coarse check costs no I/O. The current polygons, not the box, select the zones at read time.
            if ((resort.Latitude is >= 24 and <= 49.5 && resort.Longitude is >= -125 and <= -66)
                || (resort.Latitude is >= 51 and <= 72 && (resort.Longitude <= -129 || resort.Longitude >= 172)))
            {
                resort.Features.TryAddKeyed<IAvalancheDangerFeature>(Registration.Id,
                    new DangerFeature(provider._catalog, context.User.Providers, resort.Latitude, resort.Longitude));
            }
            return next();
        }
    }

    private sealed class DangerFeature(AvalancheZoneCatalog<AvalancheDanger> catalog, IUserProviders choices, double latitude, double longitude)
        : IAvalancheDangerFeature
    {
        public async Task<IReadOnlyList<AvalancheDanger>> ReadAsync(CancellationToken ct) =>
            await choices.IsEnabledAsync(Registration.Id, ct)
                ? await catalog.FindAsync(latitude, longitude, ct) ?? throw new AvalancheDangerUnavailableException()
                : [];
    }

    private sealed record Collection(string? Type, Feature?[]? Features);
    private sealed record Feature(JsonElement Geometry, Properties? Properties);
    private sealed record Properties(string? Name, string? Center, string? Link, string? CenterLink, string? Timezone,
        string? StartDate, string? EndDate, string? Danger, int? DangerLevel, bool OffSeason, Warning? Warning);
    private sealed record Warning(JsonElement Product);
}
