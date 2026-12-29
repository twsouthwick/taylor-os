using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

/// <summary>A camera WSDOT lists, with the snapshot URL on <see cref="WsdotCameraCatalog.ImageHost"/>.</summary>
internal sealed record WsdotCamera(string Id, string Name, Uri Image);

/// <summary>
/// WSDOT's public highway camera RSS, shared across owners. A successful read is reused for <see cref="RefreshInterval"/>.
/// When a refresh fails, the last good copy is kept and the feed isn't requested again for <see cref="RetryInterval"/>.
/// Only items with an HTTPS snapshot on <see cref="ImageHost"/> are listed; item descriptions and update times are ignored.
/// </summary>
internal sealed class WsdotCameraCatalog(IHttpClientFactory clients, TimeProvider clock, ILogger<WsdotCameraCatalog> logger)
    : ITrafficCameraCatalog
{
    internal static IntegrationProvider Registration { get; } = new("wsdot", "WSDOT")
    {
        Description = "Washington State highway camera snapshots",
        Capabilities = [typeof(ITrafficCameraCatalog)],
        SetupCapabilities = [typeof(ITrafficCameraCatalog)],
    };

    internal const string Client = "wsdot-cameras";
    internal const string ImageHost = "images.wsdot.wa.gov";
    internal const int MaxFeedBytes = 8 * 1024 * 1024;
    internal static readonly Uri FeedUrl = new("https://apps.wsdot.wa.gov/traffic/api/HighwayCameras/rss.aspx");
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Catalog? _current;
    private DateTimeOffset? _failedAt;

    public IntegrationProvider Provider => Registration;
    public bool SupportsBrowsing => true;

    public bool? IsListedInCache(string cameraId) => Volatile.Read(ref _current) is { } current && IsFresh(current)
        ? current.ById.ContainsKey(cameraId) : null;

    public async Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        query = query.Trim();
        if (query.Length == 0)
            return [];
        if (query.Length > ITrafficCameraCatalog.MaxQueryLength)
            query = query[..ITrafficCameraCatalog.MaxQueryLength];

        var catalog = await ReadAsync(ct);
        return [.. catalog.Cameras.Where(camera => camera.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(ITrafficCameraCatalog.MaxResults).Select(camera => new TrafficCameraListing(camera.Id, camera.Name))];
    }

    public async Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        var catalog = await ReadAsync(ct);
        return catalog.ById.TryGetValue(cameraId, out var camera) ? new(camera.Id, camera.Name) : null;
    }

    public async Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Groups.Summaries;
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Groups.ById.GetValueOrDefault(groupId) ?? [];
    }

    /// <summary>The listed camera with <paramref name="cameraId"/> and its snapshot URL, without checking the owner's opt-in.</summary>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    internal async Task<WsdotCamera?> FindCameraAsync(string cameraId, CancellationToken ct) =>
        (await ReadAsync(ct)).ById.GetValueOrDefault(cameraId);

    private async Task<Catalog> ReadAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _current) is { } current && IsFresh(current))
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_current is { } fresh && IsFresh(fresh))
                return fresh;
            if (_failedAt is { } failed && clock.GetUtcNow() - failed < RetryInterval)
                return _current ?? throw new TrafficCatalogUnavailableException();

            try
            {
                var cameras = await FetchAsync(ct);
                var catalog = new Catalog(cameras, cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal),
                    WsdotCameraGroups.Create(cameras), clock.GetUtcNow());
                _failedAt = null;
                Volatile.Write(ref _current, catalog);
                return catalog;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                or InvalidDataException or XmlException or OperationCanceledException)
            {
                logger.LogWarning("Cannot refresh the WSDOT camera catalog ({FailureType}).", ex.GetType().Name);
                _failedAt = clock.GetUtcNow();
                return _current ?? throw new TrafficCatalogUnavailableException();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh(Catalog catalog) => clock.GetUtcNow() - catalog.FetchedAt < RefreshInterval;

    private async Task<IReadOnlyList<WsdotCamera>> FetchAsync(CancellationToken ct)
    {
        // One deadline covers the headers and the body, so a stalled response can't hold the gate for every owner.
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The WSDOT camera feed returned {(int)response.StatusCode}.");
        var body = await BoundedContent.ReadAsync(response.Content, MaxFeedBytes, linked.Token)
            ?? throw new InvalidDataException("The WSDOT camera feed is too large.");
        using var stream = new MemoryStream(body, writable: false);
        return Parse(stream);
    }

    /// <summary>Reads the RSS items into cameras, skipping items that aren't valid or aren't hosted on <see cref="ImageHost"/>.</summary>
    /// <exception cref="InvalidDataException">The feed isn't RSS or lists no valid camera.</exception>
    internal static IReadOnlyList<WsdotCamera> Parse(Stream stream)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        XDocument document;
        using (var reader = XmlReader.Create(stream, settings))
            document = XDocument.Load(reader);

        var channel = document.Root is { Name.LocalName: "rss" } rss ? rss.Element("channel") : null;
        if (channel is null)
            throw new InvalidDataException("The WSDOT camera feed isn't RSS.");

        var cameras = new List<WsdotCamera>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in channel.Elements("item"))
        {
            var id = item.Element("guid")?.Value.Trim();
            var name = item.Element("title")?.Value.Trim();
            var link = item.Element("link")?.Value.Trim();
            if (IsValidId(id) && name is { Length: > 0 and <= TrafficCameraListing.MaxNameLength }
                && TryReadImage(link, out var image) && seen.Add(id))
                cameras.Add(new(id, name, image));
        }
        return cameras.Count > 0 ? cameras : throw new InvalidDataException("The WSDOT camera feed lists no valid cameras.");
    }

    private static bool IsValidId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? id) =>
        id is { Length: > 0 and <= TrafficCameraListing.MaxIdLength }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool TryReadImage(string? link, out Uri image)
    {
        image = null!;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || !string.Equals(uri.IdnHost, ImageHost, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Length <= 1)
            return false;
        image = uri;
        return true;
    }

    private sealed record Catalog(IReadOnlyList<WsdotCamera> Cameras, IReadOnlyDictionary<string, WsdotCamera> ById,
        WsdotCameraGroups Groups, DateTimeOffset FetchedAt);
}
