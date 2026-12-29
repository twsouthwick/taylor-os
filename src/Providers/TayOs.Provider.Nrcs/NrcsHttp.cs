using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Provider.Nrcs;

/// <summary>Reads the AWDB REST API with one deadline over the headers and the body, so a stalled response can't hold a gate.</summary>
internal static class NrcsHttp
{
    internal const string Client = "nrcs-awdb";
    internal static readonly Uri BaseUrl = new("https://wcc.sc.egov.usda.gov/awdbRestApi/services/v1/");
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    public static async Task<T> GetAsync<T>(IHttpClientFactory clients, TimeProvider clock, Uri url, long maxBytes,
        Func<byte[], T> parse, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The NRCS AWDB API returned {(int)response.StatusCode}.");
        var body = await BoundedContent.ReadAsync(response.Content, maxBytes, linked.Token)
            ?? throw new InvalidDataException("The NRCS AWDB response is too large.");
        return parse(body);
    }
}

/// <summary>
/// One shared value that is refetched after <c>refresh</c>. A failed fetch keeps the last good value and isn't retried for
/// <c>retry</c>, so an outage doesn't send a request per read.
/// </summary>
internal sealed class KeepLastGood<T>(TimeProvider clock, TimeSpan refresh, TimeSpan retry) where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Entry? _current;
    private DateTimeOffset? _failedAt;

    private T? Fresh => Volatile.Read(ref _current) is { } entry && clock.GetUtcNow() - entry.FetchedAt < refresh ? entry.Value : null;

    /// <summary>The fresh value, a newly fetched one, or the last good one after a failure; null when none was ever read.</summary>
    public async Task<T?> ReadAsync(Func<CancellationToken, Task<T>> fetch, ILogger logger, string what, CancellationToken ct)
    {
        if (Fresh is { } current)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh is { } fresh)
                return fresh;
            if (_failedAt is { } failed && clock.GetUtcNow() - failed < retry)
                return _current?.Value;

            try
            {
                var value = await fetch(ct);
                _failedAt = null;
                Volatile.Write(ref _current, new Entry(value, clock.GetUtcNow()));
                return value;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                or InvalidDataException or JsonException or OperationCanceledException)
            {
                logger.LogWarning("Cannot refresh the SNOTEL {What} ({FailureType}).", what, ex.GetType().Name);
                _failedAt = clock.GetUtcNow();
                return _current?.Value;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record Entry(T Value, DateTimeOffset FetchedAt);
}
