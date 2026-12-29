using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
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

    private readonly ConditionalWeakTable<IUserProviders, OwnerOptIn> _optIns = new();

    /// <exception cref="InvalidDataException">A zone failed validation and has no ID to keep its last good entry by.</exception>
    private static AvalancheZoneRead<AvalancheDanger> Parse(JsonDocument document, ILogger logger)
    {
        var catalog = document.Deserialize<Collection>(Json);
        if (catalog is not { Type: "FeatureCollection", Features: { } features })
            throw new InvalidDataException("Expected an Avalanche.org GeoJSON feature collection.");

        List<AvalancheZone<AvalancheDanger>> zones = [];
        HashSet<string> rejected = [];
        foreach (var feature in features)
        {
            var id = feature?.Id is { ValueKind: JsonValueKind.Number or JsonValueKind.String } value ? value.ToString() : null;
            try
            {
                if (id is null)
                    throw new InvalidDataException("The forecast zone has no ID.");
                if (feature?.Properties is not { Name.Length: > 0, Center.Length: > 0 } properties)
                    throw new InvalidDataException("The forecast zone or center is missing.");

                var start = ReadDate(properties.StartDate, properties.Timezone);
                var end = ReadDate(properties.EndDate, properties.Timezone);
                var level = properties is { OffSeason: false, DangerLevel: >= 1 and <= 5 }
                    && Enum.TryParse<AvalancheDangerLevel>(properties.Danger, ignoreCase: true, out var parsed)
                    && (int)parsed == properties.DangerLevel ? parsed : AvalancheDangerLevel.NoRating;
                var warning = properties.Warning is { Product.ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } issued
                    ? new AvalancheWarning(ReadDate(issued.StartDate, properties.Timezone), ReadDate(issued.EndDate, properties.Timezone))
                    : null;

                // A rating is shown only with a verified link to the zone's forecast; otherwise link to the center's site.
                var forecast = ForecastLink(properties.Link);
                var site = forecast is null;
                forecast ??= ForecastLink(properties.CenterLink)
                    ?? throw new InvalidDataException("The forecast zone has no HTTPS link.");
                var danger = new AvalancheDanger(properties.Name, properties.Center, site ? AvalancheDangerLevel.NoRating : level,
                    start, end, warning, forecast, Credit) { LinksToCenterSite = site };
                zones.Add(new(id, AvalancheZoneGeometry.Parse(feature.Geometry), danger));
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning("Skipping an invalid Avalanche.org zone: {Reason}", ex.Message);
                // Without an ID the zone's last good entry can't be kept, so keep the whole previous catalog instead.
                if (id is null)
                    throw;
                rejected.Add(id);
            }
        }
        return new(zones, rejected);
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
                    new DangerFeature(provider._catalog, provider.OptIn(context.User), resort.Latitude, resort.Longitude));
            }
            return next();
        }
    }

    private OwnerOptIn OptIn(ITayOsUser user) =>
        _optIns.GetValue(user.Providers, providers => new(providers, user.Features.Get<IUserChanges>()));

    /// <summary>
    /// The owner's opt-in, read once for all of their resorts until the owner's provider choices change or the change watch
    /// expires on its poll. Without a change watch every read checks the store.
    /// </summary>
    private sealed class OwnerOptIn(IUserProviders choices, IUserChanges? changes)
    {
        private readonly Lock _gate = new();
        private Task<bool>? _read;
        private IChangeToken? _token;

        public Task<bool> IsEnabledAsync(CancellationToken ct)
        {
            if (changes is null)
                return choices.IsEnabledAsync(Registration.Id, ct);

            Task<bool> read;
            lock (_gate)
            {
                if (_read is null || _token is not { HasChanged: false } || _read.IsFaulted || _read.IsCanceled)
                {
                    // Watch before reading, so a change during the read starts a fresh one.
                    _token = changes.Watch(IUserProviders.Changed);
                    _read = choices.IsEnabledAsync(Registration.Id, CancellationToken.None);
                }
                read = _read;
            }
            return read.WaitAsync(ct);
        }
    }

    private sealed class DangerFeature(AvalancheZoneCatalog<AvalancheDanger> catalog, OwnerOptIn optIn, double latitude, double longitude)
        : IAvalancheDangerFeature
    {
        public async Task<IReadOnlyList<AvalancheDanger>> ReadAsync(CancellationToken ct) =>
            await optIn.IsEnabledAsync(ct)
                ? await catalog.FindAsync(latitude, longitude, ct) ?? throw new AvalancheDangerUnavailableException()
                : [];
    }

    private sealed record Collection(string? Type, Feature?[]? Features);
    private sealed record Feature(JsonElement Id, JsonElement Geometry, Properties? Properties);
    private sealed record Properties(string? Name, string? Center, string? Link, string? CenterLink, string? Timezone,
        string? StartDate, string? EndDate, string? Danger, int? DangerLevel, bool OffSeason, Warning? Warning);
    private sealed record Warning(JsonElement Product, string? StartDate, string? EndDate);
}
