using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using TayOs.Components.Panes.Weather;

namespace TayOs.Services.Weather;

internal interface IRadarProvider
{
    Task<RadarReport> ReadRadarAsync(double latitude, double longitude, CancellationToken ct);
}

/// <summary>
/// Recent NOAA/NWS MRMS base reflectivity frames and an NWS reference map, fetched server-side and returned as
/// validated PNG data URLs so the browser never contacts the provider.
/// </summary>
internal sealed class NoaaRadarProvider(IHttpClientFactory clients, TimeProvider clock, ILogger<NoaaRadarProvider> logger)
    : IRadarProvider, IDisposable
{
    internal const string RadarClient = "weather-radar";
    internal const int MaxFrames = 10;

    private const string ImageServer = "eventdriven/rest/services/radar/radar_base_reflectivity_time/ImageServer";
    private const string ReferenceMap = "static/rest/services/nws_reference_maps/nws_reference_map/MapServer";
    private const double HalfWidthMetres = 200_000;
    private const double EarthRadius = 6_378_137;

    // Frames are immutable once published, so they are cached by raster and view until they leave the provider's window.
    private readonly MemoryCache _images = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    private readonly SemaphoreSlim _downloads = new(4);

    public async Task<RadarReport> ReadRadarAsync(double latitude, double longitude, CancellationToken ct)
    {
        // About 1 km of precision is ample for a 400 km map and sends the provider no more than it needs.
        latitude = Math.Round(latitude, 2);
        longitude = Math.Round(longitude, 2);
        using var client = clients.CreateClient(RadarClient);

        var frames = await QueryFramesAsync(client, latitude, longitude, ct);
        if (frames.Count == 0)
        {
            // An empty point query means no coverage only while the service is publishing frames elsewhere.
            if ((await QueryFramesAsync(client, null, null, ct)).Count == 0)
            {
                logger.LogWarning("NOAA/NWS radar returned no frames.");
                throw new RadarUnavailableException();
            }
            return RadarReport.NotCovered(clock.GetUtcNow());
        }

        var view = View(latitude, longitude);
        var baseMap = ReadImageAsync(client, $"base:{view}", BaseMapPath(view), radar: false, TimeSpan.FromDays(1), ct);
        var images = frames.Select(frame => ReadImageAsync(client, $"frame:{frame.Id}:{view}", FramePath(view, frame.Id),
            radar: true, TimeSpan.FromHours(5), ct)).ToArray();
        await Task.WhenAll([baseMap, .. images]);

        return new(clock.GetUtcNow(), RadarCoverage.Covered,
            frames.Select((frame, index) => images[index].Result is { } image
                ? new RadarFrame(frame.CapturedAt, image.Precipitation ? RadarFrameState.Precipitation : RadarFrameState.NoPrecipitation, image.Url)
                : new RadarFrame(frame.CapturedAt, RadarFrameState.Unavailable, null)).ToArray(),
            baseMap.Result?.Url);
    }

    private async Task<IReadOnlyList<Frame>> QueryFramesAsync(HttpClient client, double? latitude, double? longitude, CancellationToken ct)
    {
        var query = new Dictionary<string, string?>
        {
            ["where"] = "1=1",
            ["outFields"] = "objectid,idp_validtime,name",
            ["returnGeometry"] = "false",
            ["orderByFields"] = "idp_validtime DESC",
            ["resultRecordCount"] = "60",
            ["f"] = "json",
        };
        if (latitude is { } lat && longitude is { } lon)
        {
            query["geometry"] = FormattableString.Invariant($"{lon},{lat}");
            query["geometryType"] = "esriGeometryPoint";
            query["inSR"] = "4326";
            query["spatialRel"] = "esriSpatialRelIntersects";
        }

        try
        {
            using var response = await client.GetAsync(QueryHelpers.AddQueryString($"{ImageServer}/query", query), ct);
            response.EnsureSuccessStatusCode();
            var reply = await response.Content.ReadFromJsonAsync<QueryReply>(ct)
                ?? throw new InvalidDataException("Missing radar catalog.");
            if (reply.Error is not null || reply.Features is null)
                throw new InvalidDataException("The radar catalog returned an error.");

            var frames = reply.Features.Select(feature => feature.Attributes)
                .Where(row => row is { ObjectId: > 0, ValidTime: { } time, Name.Length: > 0 }
                    && time > 0 && time <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                .Select(row => new Frame(row!.ObjectId, DateTimeOffset.FromUnixTimeMilliseconds(row.ValidTime!.Value), Region(row.Name!)))
                .OrderByDescending(frame => frame.CapturedAt).ToArray();
            if (frames.Length == 0) return [];

            // Each region (CONUS, Alaska, Hawaii, Caribbean, Guam) is a separate mosaic; animate only the latest one.
            var region = frames[0].Region;
            return frames.Where(frame => frame.Region == region).DistinctBy(frame => frame.CapturedAt)
                .Take(MaxFrames).Reverse().ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("NOAA/NWS radar catalog failed ({FailureType}, status {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            throw new RadarUnavailableException();
        }
    }

    private static string Region(string name) => name.Split('_', 2)[0];

    private async Task<Image?> ReadImageAsync(HttpClient client, string key, string path, bool radar, TimeSpan lifetime,
        CancellationToken ct)
    {
        if (_images.TryGetValue(key, out Image? cached)) return cached;

        await _downloads.WaitAsync(ct);
        try
        {
            if (_images.TryGetValue(key, out cached)) return cached;
            using var response = await client.GetAsync(path, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "image/png")
                throw new InvalidDataException("The radar service did not return a PNG.");

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            bool precipitation;
            if (radar)
                precipitation = RadarPng.HasVisiblePixels(bytes, RadarReport.Width, RadarReport.Height)
                    ?? throw new InvalidDataException("Unexpected radar image format.");
            else if (!RadarPng.IsPng(bytes, RadarReport.Width, RadarReport.Height))
                throw new InvalidDataException("Unexpected base map format.");
            else
                precipitation = false;

            var image = new Image("data:image/png;base64," + Convert.ToBase64String(bytes), precipitation);
            _images.Set(key, image, new MemoryCacheEntryOptions { Size = image.Url.Length, AbsoluteExpirationRelativeToNow = lifetime });
            return image;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("NOAA/NWS {RadarImage} failed ({FailureType}, status {Status}).",
                radar ? "radar frame" : "base map", ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            return null;
        }
        finally
        {
            _downloads.Release();
        }
    }

    /// <summary>A Web Mercator box centered on the place, about 400 km across at its latitude.</summary>
    internal static string View(double latitude, double longitude)
    {
        var x = EarthRadius * longitude * Math.PI / 180;
        var clamped = Math.Clamp(latitude, -85, 85) * Math.PI / 180;
        var y = EarthRadius * Math.Log(Math.Tan(Math.PI / 4 + clamped / 2));
        var halfWidth = HalfWidthMetres / Math.Cos(clamped);
        var halfHeight = halfWidth * RadarReport.Height / RadarReport.Width;
        return string.Join(',', new[] { x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight }
            .Select(value => value.ToString("F0", CultureInfo.InvariantCulture)));
    }

    private static string FramePath(string view, long id) => QueryHelpers.AddQueryString($"{ImageServer}/exportImage",
        new Dictionary<string, string?>
        {
            ["bbox"] = view,
            ["bboxSR"] = "3857",
            ["imageSR"] = "3857",
            ["size"] = Size,
            ["format"] = "png32",
            ["interpolation"] = "RSP_NearestNeighbor",
            ["mosaicRule"] = $$"""{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[{{id.ToString(CultureInfo.InvariantCulture)}}]}""",
            ["f"] = "image",
        });

    private static string BaseMapPath(string view) => QueryHelpers.AddQueryString($"{ReferenceMap}/export",
        new Dictionary<string, string?>
        {
            ["bbox"] = view,
            ["bboxSR"] = "3857",
            ["imageSR"] = "3857",
            ["size"] = Size,
            ["layers"] = "show:2,3",
            ["format"] = "png",
            ["transparent"] = "false",
            ["f"] = "image",
        });

    private static readonly string Size = FormattableString.Invariant($"{RadarReport.Width},{RadarReport.Height}");

    public void Dispose()
    {
        _images.Dispose();
        _downloads.Dispose();
    }

    private sealed record Frame(long Id, DateTimeOffset CapturedAt, string Region);

    private sealed record Image(string Url, bool Precipitation);

    private sealed record QueryReply(QueryFeature[]? Features, JsonElement? Error);

    private sealed record QueryFeature(QueryAttributes? Attributes);

    private sealed record QueryAttributes(
        [property: JsonPropertyName("objectid")] long ObjectId,
        [property: JsonPropertyName("idp_validtime")] long? ValidTime,
        string? Name);
}

/// <summary>Validates provider PNGs and checks radar frames for any visible echo.</summary>
internal static class RadarPng
{
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Whether <paramref name="png"/> is a complete, non-interlaced PNG of the expected size.</summary>
    public static bool IsPng(byte[] png, int width, int height) => Inflate(png, width, height) is not null;

    /// <summary>Whether an 8-bit RGBA, non-interlaced PNG has any non-transparent pixel, or null for any other image.</summary>
    public static bool? HasVisiblePixels(byte[] png, int width, int height)
    {
        if (Header(png) is not { BitDepth: 8, ColorType: 6 } || Inflate(png, width, height) is not { } data)
            return null;

        const int pixel = 4;
        var stride = width * pixel;
        var previous = new byte[stride];
        var row = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var start = y * (stride + 1);
            var filter = data[start];
            data.AsSpan(start + 1, stride).CopyTo(row);
            for (var x = 0; x < stride; x++)
            {
                int left = x >= pixel ? row[x - pixel] : 0, up = previous[x], corner = x >= pixel ? previous[x - pixel] : 0;
                row[x] = (byte)(row[x] + filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, corner),
                    _ => 0,
                });
            }
            for (var x = pixel - 1; x < stride; x += pixel)
                if (row[x] != 0) return true;
            (previous, row) = (row, previous);
        }
        return false;
    }

    /// <summary>
    /// The filtered scanlines of a structurally complete PNG: every chunk in bounds, image data present, an end chunk,
    /// and exactly one scanline per row with a valid filter. Null for anything else.
    /// </summary>
    private static byte[]? Inflate(byte[] png, int width, int height)
    {
        if (Header(png) is not { Interlace: 0 } header || header.Width != width || header.Height != height
            || BitsPerPixel(header) is not { } bits)
            return null;

        using var data = new MemoryStream();
        var ended = false;
        for (var offset = Signature.Length; offset + 12 <= png.Length && !ended;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            if (length < 0 || length > png.Length - offset - 12) return null;
            var type = png.AsSpan(offset + 4, 4);
            if (type.SequenceEqual("IDAT"u8)) data.Write(png, offset + 8, length);
            ended = type.SequenceEqual("IEND"u8);
            offset += 12 + length;
        }
        if (!ended || data.Length == 0) return null;

        var stride = (width * bits + 7) / 8;
        var rows = new byte[height * (stride + 1)];
        data.Position = 0;
        try
        {
            using var inflate = new ZLibStream(data, CompressionMode.Decompress);
            inflate.ReadExactly(rows);
            if (inflate.ReadByte() != -1) return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }

        for (var y = 0; y < height; y++)
            if (rows[y * (stride + 1)] > 4) return null;
        return rows;
    }

    private static int? BitsPerPixel(PngHeader header) => (header.ColorType, header.BitDepth) switch
    {
        (0, 1 or 2 or 4 or 8 or 16) => header.BitDepth,
        (3, 1 or 2 or 4 or 8) => header.BitDepth,
        (2, 8 or 16) => header.BitDepth * 3,
        (4, 8 or 16) => header.BitDepth * 2,
        (6, 8 or 16) => header.BitDepth * 4,
        _ => null,
    };

    private static int Paeth(int left, int up, int corner)
    {
        var estimate = left + up - corner;
        int toLeft = Math.Abs(estimate - left), toUp = Math.Abs(estimate - up), toCorner = Math.Abs(estimate - corner);
        return toLeft <= toUp && toLeft <= toCorner ? left : toUp <= toCorner ? up : corner;
    }

    private static PngHeader? Header(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || !png.StartsWith(Signature) || !png.Slice(12, 4).SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadInt32BigEndian(png[8..]) != 13)
            return null;
        return new(BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]),
            png[24], png[25], png[28]);
    }

    private sealed record PngHeader(int Width, int Height, byte BitDepth, byte ColorType, byte Interlace);
}
