using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using TayOs.Services;

namespace TayOs.Components.Cards;

internal sealed class CardImageFetcher(IHttpClientFactory clients, TimeProvider clock, ILogger<CardImageFetcher> logger)
{
    internal const string ClientName = "CardImages";
    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan MaxFreshness = TimeSpan.FromMinutes(10);

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct)
    };

    internal async Task<CardImageBytes?> FetchAsync(Uri source, CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        var started = clock.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return Reject("upstream status");

            if (FreshUntil(response, clock.GetElapsedTime(started)) is not { } expires)
                return Reject("upstream cache restrictions");

            var headers = response.Content.Headers;
            var contentType = headers.ContentType?.MediaType?.ToLowerInvariant();
            if (contentType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp") ||
                headers.NonValidated.Contains("Content-Encoding") || headers.NonValidated.Contains("Content-Range"))
                return Reject("unsupported content headers");

            if (headers.ContentLength is <= 0 or > MaxBytes)
                return Reject("image size");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = await ReadBoundedAsync(stream, headers.ContentLength, ct);
            if (bytes is null || CardImageFormat.Detect(bytes) != contentType)
                return Reject("image size or format");

            return new(bytes, contentType, expires);
        }
        catch (HttpRequestException)
        {
            return Reject("outbound request failed");
        }
        catch (IOException)
        {
            return Reject("upstream read failed");
        }
    }

    private DateTimeOffset? FreshUntil(HttpResponseMessage response, TimeSpan networkTime)
    {
        var headers = response.Headers;
        if (headers.NonValidated.Contains("Vary") || headers.NonValidated.Contains("Set-Cookie")
            || headers.Pragma.Any(value => value.Name.Equals("no-cache", StringComparison.OrdinalIgnoreCase)))
            return null;

        CacheControlHeaderValue? cache = null;
        if (headers.NonValidated.TryGetValues("Cache-Control", out var values)
            && !CacheControlHeaderValue.TryParse(string.Join(",", values), out cache))
            return null;
        if (cache is { NoStore: true } or { NoCache: true } or { Private: true })
            return null;

        var now = clock.GetUtcNow();
        var ageHeader = headers.Age;
        var date = headers.Date;
        var age = ageHeader ?? TimeSpan.Zero;
        if (age < TimeSpan.Zero || age >= MaxFreshness ||
            (ageHeader is null && headers.NonValidated.Contains("Age")) ||
            (date is null && headers.NonValidated.Contains("Date")))
            return null;

        var apparentAge = date is { } sent ? now - sent : TimeSpan.Zero;
        var correctedAge = age + networkTime;
        var currentAge = apparentAge > correctedAge ? apparentAge : correctedAge;
        var lifetime = MaxFreshness;
        if (cache?.MaxAge is { } maxAge && maxAge < lifetime)
            lifetime = maxAge;
        if (cache?.SharedMaxAge is { } sharedMaxAge && sharedMaxAge < lifetime)
            lifetime = sharedMaxAge;
        if (cache?.MaxAge is null && cache?.SharedMaxAge is null && response.Content.Headers.NonValidated.Contains("Expires"))
        {
            if (response.Content.Headers.Expires is not { } expires)
                return null;

            var expiresAfter = expires - (date ?? now);
            if (expiresAfter < lifetime)
                lifetime = expiresAfter;
        }

        return lifetime > currentAge ? now + (lifetime - currentAge) : null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, long? length, CancellationToken ct)
    {
        using var body = new MemoryStream((int)(length ?? 0));
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxBytes - (int)body.Length + 1)), ct)) != 0)
            {
                if (body.Length + read > MaxBytes)
                    return null;

                body.Write(buffer, 0, read);
            }

            return length is null || body.Length == length ? body.ToArray() : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private CardImageBytes? Reject(string reason)
    {
        logger.LogDebug("Adaptive Card image unavailable: {Reason}.", reason);
        return null;
    }
}

internal sealed record CardImageBytes(ReadOnlyMemory<byte> Bytes, string ContentType, DateTimeOffset Expires);
