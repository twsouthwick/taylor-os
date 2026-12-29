using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Plugins;

public sealed record AvalancheZone<TReport>(AvalancheZoneGeometry Geometry, TReport Report);

/// <summary>One process-wide snapshot per public forecast source. Readers share a refresh and can cancel their own wait.</summary>
public sealed class AvalancheZoneCatalog<TReport>(TimeProvider clock, ILogger logger,
    Func<CancellationToken, Task<AvalancheZone<TReport>[]>> fetch)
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
            var zones = await fetch(deadline.Token);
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
