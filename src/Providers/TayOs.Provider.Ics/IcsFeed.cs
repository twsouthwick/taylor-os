using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;

namespace TayOs.Provider.Ics;

internal sealed record IcsDownload(byte[] Body, EntityTagHeaderValue? ETag, DateTimeOffset? LastModified);
internal readonly record struct IcsCacheKey(Guid Owner, string Account, Guid Revision);

internal sealed class IcsFeedCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });

    public IcsDownload? Get(IcsCacheKey key) => _cache.Get<IcsDownload>(key);
    public void Remove(IcsCacheKey key) => _cache.Remove(key);
    public void Save(IcsCacheKey key, IcsDownload download) =>
        _cache.Set(key, download, new MemoryCacheEntryOptions
        {
            Size = download.Body.Length,
            SlidingExpiration = TimeSpan.FromHours(1)
        });

    public void Dispose() => _cache.Dispose();
}

internal sealed class IcsReadFeature(HttpClient client, IcsFeedCache cache, IcsCacheKey key, string name) : ICalendarReadFeature
{
    public async Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var download = await IcsFeed.DownloadAsync(client, cache.Get(key), ct);
        var calendar = IcsFeed.Parse(download.Body, from, until, ct);
        if (download.ETag is not null || download.LastModified is not null)
            cache.Save(key, download);
        else
            cache.Remove(key);
        return [calendar with { Name = name }];
    }
}

internal static class IcsFeed
{
    internal const int MaxBodyBytes = 4 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static async Task<IcsDownload> DownloadAsync(HttpClient client, IcsDownload? cached, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, client.BaseAddress);
        request.Headers.Accept.Add(new("text/calendar"));
        if (cached?.ETag is { } etag)
            request.Headers.IfNoneMatch.Add(etag);
        request.Headers.IfModifiedSince = cached?.LastModified;

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return cached is null ? throw Unreadable("download") : cached with
                {
                    ETag = response.Headers.ETag ?? cached.ETag,
                    LastModified = response.Content.Headers.LastModified ?? cached.LastModified
                };
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            if (!response.IsSuccessStatusCode)
                throw new AccountProviderException(AccountProviderFailure.Transient);
            if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentLength > MaxBodyBytes)
                throw Unreadable("download");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(bytes, ct);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxBodyBytes)
                    throw Unreadable("download");
                buffer.Write(bytes, 0, read);
            }
            return new(buffer.ToArray(), response.Headers.ETag, response.Content.Headers.LastModified);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    internal static ProviderCalendar Parse(byte[] body, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        try
        {
            var text = Utf8.GetString(body).TrimStart('\uFEFF');
            CheckEnvelope(text, ct);
            var calendar = Ical.Net.Calendar.Load(text) ?? throw Unreadable("parse");
            if (calendar.Version != "2.0")
                throw Unreadable("parse");
            var name = (calendar.Properties["X-WR-CALNAME"]?.Value as string)?.Trim();
            if (name is not { Length: > 0 and <= 256 } || name.Any(char.IsControl))
                name = "ICS calendar";
            return new("primary", name, new IcsOccurrences(calendar, from, until, ct).Read());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException
            or OverflowException or Ical.Net.Evaluation.EvaluationException or TimeZoneNotFoundException
            or System.Runtime.Serialization.SerializationException or NodaTime.TimeZones.DateTimeZoneNotFoundException)
        {
            // Library exceptions can include feed contents. Never keep them as inner exceptions.
            throw Unreadable("parse or expansion");
        }
    }

    private static void CheckEnvelope(string text, CancellationToken ct)
    {
        // The library tolerates partial input; never replace a saved agenda with a truncated calendar.
        using var lines = new StringReader(text);
        var scopes = new Stack<string>();
        var complete = false;
        var unfoldedLength = 0;
        while (lines.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length == 0)
                continue;
            unfoldedLength = line[0] is ' ' or '\t' ? unfoldedLength + line.Length : line.Length;
            if (unfoldedLength > 64 * 1024)
                throw Unreadable("line limit");
            if (complete || scopes.Count == 0 && !line.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
                throw Unreadable("parse");
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                if (scopes.Count >= 8)
                    throw Unreadable("parse");
                scopes.Push(line[6..]);
            }
            else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (!scopes.TryPop(out var scope) || !line.AsSpan(4).Equals(scope, StringComparison.OrdinalIgnoreCase))
                    throw Unreadable("parse");
                complete = scopes.Count == 0;
            }
        }
        if (!complete)
            throw Unreadable("parse");
    }

    internal static CalendarPayloadException Unreadable(string stage) => new(stage, "VCALENDAR");
}
