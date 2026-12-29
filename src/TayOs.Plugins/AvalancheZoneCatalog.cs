using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>A zone keyed by its stable source ID.</summary>
public sealed record AvalancheZone<TReport>(string Id, AvalancheZoneGeometry Geometry, TReport Report);

/// <summary>
/// One read of a source's catalog: the zones that parsed and the IDs of listed zones that failed validation. The catalog
/// keeps its last good entry for each rejected ID.
/// </summary>
public sealed record AvalancheZoneRead<TReport>(IReadOnlyList<AvalancheZone<TReport>> Zones, IReadOnlyCollection<string> Rejected);

/// <summary>
/// One process-wide snapshot per public forecast source. Readers share a refresh and can cancel their own wait. A failed
/// refresh keeps the last good snapshot, and a zone that fails validation keeps its last good entry.
/// </summary>
public sealed class AvalancheZoneCatalog<TReport>(TimeProvider clock, ILogger logger,
    Func<CancellationToken, Task<AvalancheZoneRead<TReport>>> fetch)
{
    private readonly object _gate = new();
    private Task<AvalancheZone<TReport>[]?>? _refresh;
    private AvalancheZone<TReport>[]? _lastGood;
    private DateTimeOffset _nextRefresh = DateTimeOffset.MinValue;

    /// <summary>Returns null when no successful snapshot is available, or the reports for every containing zone.</summary>
    public async Task<IReadOnlyList<TReport>?> FindAsync(double latitude, double longitude, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<AvalancheZone<TReport>[]?> refresh;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_refresh is null || (_refresh.IsCompleted && now >= _nextRefresh))
            {
                _nextRefresh = now.AddMinutes(30);
                _refresh = RefreshAsync();
            }
            refresh = _refresh;
        }
        var zones = await refresh.WaitAsync(ct);
        return zones is null ? null : [.. zones.Where(zone => zone.Geometry.Contains(latitude, longitude)).Select(zone => zone.Report)];
    }

    private async Task<AvalancheZone<TReport>[]?> RefreshAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), clock);
        try
        {
            var read = await fetch(deadline.Token);
            AvalancheZone<TReport>[] zones = [.. read.Zones,
                .. (_lastGood ?? []).Where(zone => read.Rejected.Contains(zone.Id))];
            if (zones.Length == 0)
                throw new InvalidDataException("The forecast catalog contains no zones.");
            return _lastGood = zones;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or JsonException or OperationCanceledException)
        {
            logger.LogWarning("Cannot refresh the avalanche forecast catalog ({FailureType}).", ex.GetType().Name);
            return _lastGood;
        }
    }
}

public static class AvalancheZoneTransport
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct),
    };

    public static async Task<JsonDocument> FetchJsonAsync(HttpClient client, Uri endpoint, CancellationToken ct)
    {
        using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await BoundedContent.ReadAsync(response.Content, 8 * 1024 * 1024, ct)
            ?? throw new InvalidDataException("The forecast catalog exceeds the response limit.");
        return JsonDocument.Parse(bytes);
    }
}
