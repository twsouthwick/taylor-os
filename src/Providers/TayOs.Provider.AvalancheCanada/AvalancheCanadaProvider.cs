using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.AvalancheCanada;

internal sealed class AvalancheCanadaProvider(IHttpClientFactory clients, TimeProvider clock, ILogger<AvalancheCanadaProvider> logger)
{
    internal static IntegrationProvider Registration { get; } = new("avalanche-canada", "Avalanche Canada")
    {
        Description = "Canadian backcountry avalanche danger for saved ski resorts",
        Capabilities = [typeof(IAvalancheDangerFeature)],
        RequiresSetup = true,
    };

    private static readonly Uri Api = new("https://api.avalanche.ca/forecasts/en/");
    private static readonly AvalancheCredit Credit = new("Avalanche Canada", new("https://avalanche.ca/"));
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly AvalancheZoneCatalog<AvalancheDanger> _catalog = new(clock, logger, async ct =>
    {
        using var client = clients.CreateClient(Registration.Id);
        using var areas = await AvalancheZoneTransport.FetchJsonAsync(client, new(Api, "areas"), ct);
        using var metadata = await AvalancheZoneTransport.FetchJsonAsync(client, new(Api, "metadata"), ct);
        using var products = await AvalancheZoneTransport.FetchJsonAsync(client, new(Api, "products"), ct);
        return Parse(areas, metadata, products, logger);
    });

    private readonly ConditionalWeakTable<IUserProviders, OwnerOptIn> _optIns = new();

    private static AvalancheZoneRead<AvalancheDanger> Parse(JsonDocument areas, JsonDocument metadata, JsonDocument products, ILogger logger)
    {
        if (areas.Deserialize<Collection>(Json) is not { Type: "FeatureCollection", Features: { } features })
            throw new InvalidDataException("Expected an Avalanche Canada GeoJSON feature collection.");
        var summaries = ReadList<Metadata>(metadata).ToLookup(item => item.Area?.Id, StringComparer.Ordinal);
        var validity = ReadList<Product>(products).ToLookup(item => (item.Area?.Id, item.Id));
        List<AvalancheZone<AvalancheDanger>> zones = [];
        HashSet<string> rejected = new(StringComparer.Ordinal);

        foreach (var feature in features)
        {
            if (feature?.Id is not { Length: > 0 } id)
                throw new InvalidDataException("An Avalanche Canada forecast area has no ID.");

            try
            {
                if (summaries[id].Take(2).ToArray() is not
                    [{ Area.Name: { Length: > 0 } name, Product: { Id.Length: > 0, Slug.Length: > 0 } product,
                        Owner.Display: { Length: > 0 } issuer, Url: { } url } summary]
                    || ForecastLink(url, product.Slug) is not { } link)
                    throw new InvalidDataException("The area has no unambiguous metadata with an issuing center and authoritative forecast link.");

                var level = summary.HighestDanger?.Value switch
                {
                    "low" => AvalancheDangerLevel.Low,
                    "moderate" => AvalancheDangerLevel.Moderate,
                    "considerable" => AvalancheDangerLevel.Considerable,
                    "high" => AvalancheDangerLevel.High,
                    "extreme" => AvalancheDangerLevel.Extreme,
                    _ => AvalancheDangerLevel.NoRating,
                };
                DateTimeOffset? from = null, to = null;
                if (validity[(id, product.Id)].Take(2).ToArray() is [{ Report: { } report }]
                    && ReadDate(report.DateIssued) is { } start && ReadDate(report.ValidUntil) is { } end && start < end)
                {
                    (from, to) = (start, end);
                }
                else if (level != AvalancheDangerLevel.NoRating)
                {
                    logger.LogWarning("An Avalanche Canada rating has no matching product with a valid issue and expiry window.");
                    level = AvalancheDangerLevel.NoRating;
                }

                var danger = new AvalancheDanger(name, issuer, level, from, to, null, link, Credit) { IsAreaHighestRating = true };
                zones.Add(new(id, AvalancheZoneGeometry.Parse(feature.Geometry), danger));
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning("Skipping an invalid Avalanche Canada area: {Reason}", ex.Message);
                rejected.Add(id);
            }
        }
        return new(zones, rejected);
    }

    private static IEnumerable<T> ReadList<T>(JsonDocument document) where T : class =>
        document.Deserialize<T?[]>(Json)?.OfType<T>() ?? throw new InvalidDataException("Expected an Avalanche Canada forecast list.");

    private static DateTimeOffset? ReadDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 10 } text
        && (text.EndsWith('Z') || text.AsSpan(10).ContainsAny('+', '-'))
        && value.TryGetDateTimeOffset(out var date) && date.Year is > 1 and < 9999 ? date : null;

    private static Uri? ForecastLink(string url, string slug) =>
        slug.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri is { Scheme: "https", IdnHost: "avalanche.ca", IsDefaultPort: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 }
        && (uri.AbsolutePath == $"/en/forecasts/{slug}" || uri.AbsolutePath == $"/forecasts/{slug}") ? uri : null;

    internal sealed class Link(AvalancheCanadaProvider provider) : IFeatureProvider<ISkiResortFeatureContext>
    {
        public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resort = context.Host;
            // Only the current forecast polygons determine actual coverage.
            if (resort.Latitude is >= 48 and <= 84 && resort.Longitude is >= -142 and <= -50)
                resort.Features.TryAddKeyed<IAvalancheDangerFeature>(Registration.Id,
                    new DangerFeature(provider._catalog, provider.OptIn(context.User), resort.Latitude, resort.Longitude));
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
    private sealed record Feature(string? Id, JsonElement Geometry);
    private sealed record Area(string? Id, string? Name);
    private sealed record Metadata(Area? Area, ProductReference? Product, string? Url, Owner? Owner, Danger? HighestDanger);
    private sealed record ProductReference(string? Id, string? Slug);
    private sealed record Owner(string? Display);
    private sealed record Danger(string? Value);
    private sealed record Product(string? Id, Area? Area, Report? Report);
    private sealed record Report(JsonElement DateIssued, JsonElement ValidUntil);
}
