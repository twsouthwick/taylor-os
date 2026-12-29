using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Provider.Nrcs;

/// <summary>Reads the AWDB REST API with one deadline over the headers and the body, so a stalled response can't hold a fetch.</summary>
internal static class NrcsHttp
{
    internal const string Client = "nrcs-awdb";
    internal static readonly Uri BaseUrl = new("https://wcc.sc.egov.usda.gov/awdbRestApi/services/v1/");
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    public static async Task<T> GetAsync<T>(IHttpClientFactory clients, TimeProvider clock, Uri url, long maxBytes,
        Func<byte[], T> parse)
    {
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The NRCS AWDB API returned {(int)response.StatusCode}.");
        var body = await BoundedContent.ReadAsync(response.Content, maxBytes, deadline.Token)
            ?? throw new InvalidDataException("The NRCS AWDB response is too large.");
        return parse(body);
    }
}

/// <summary>
/// One shared value that is fetched at most once per <c>interval</c>, whether the fetch succeeds or fails. A failure keeps the
/// last good value. Concurrent readers share one fetch, which runs under its own deadline, so a reader that stops waiting
/// doesn't cancel it for the others.
/// </summary>
internal sealed class KeepLastGood<T>(TimeProvider clock, TimeSpan interval) where T : class
{
    private readonly Lock _lock = new();
    private T? _current;
    private DateTimeOffset? _attemptedAt;
    private Task<T?>? _fetch;

    /// <summary>The current value, newly fetched when it's due; null when none has ever been read.</summary>
    public Task<T?> ReadAsync(Func<Task<T>> fetch, ILogger logger, string what, CancellationToken ct)
    {
        Task<T?> pending;
        lock (_lock)
        {
            if (_fetch is { IsCompleted: false } running)
                pending = running;
            else if (_attemptedAt is { } attempted && clock.GetUtcNow() - attempted < interval)
                return Task.FromResult(_current);
            else
            {
                _attemptedAt = clock.GetUtcNow();
                pending = _fetch = FetchAsync(fetch, logger, what);
            }
        }
        return pending.WaitAsync(ct);
    }

    private async Task<T?> FetchAsync(Func<Task<T>> fetch, ILogger logger, string what)
    {
        try
        {
            var value = await fetch();
            lock (_lock)
                _current = value;
            return value;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException
            or OperationCanceledException)
        {
            logger.LogWarning("Cannot refresh the SNOTEL {What} ({FailureType}).", what, ex.GetType().Name);
            lock (_lock)
                return _current;
        }
    }
}
