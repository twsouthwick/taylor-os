using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Ai;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>A saved camera selected for the snapshot status tool. The ID is the saved camera's ID, never a model argument.</summary>
internal sealed record TrafficCameraSource(long CameraId) : AgentToolResource;

/// <summary>
/// Lists the owner's saved cameras and resolves only the selected one for the user this scope was bound to. A camera is
/// selectable while it is saved and resumed, a registered snapshot reader serves its source and that provider is set up.
/// Saved camera IDs are never reused, so the grant revision derives from the saved camera; removing and adding a camera
/// again creates a new source. Turning the provider off fails resolution closed; turning it back on doesn't change the revision.
/// </summary>
internal sealed class TrafficCameraScope(ITayOsUser user, IReadOnlyList<ITrafficSnapshotReader> readers)
    : AgentToolScopeProvider<TrafficCameraSource>
{
    public override string ToolLabel => "Traffic camera";
    public override string ScopeLabel => "Saved traffic camera";
    public override string Missing => "Save a camera in Settings under Traffic cameras, or resume it, then choose it here.";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct)
    {
        var options = new List<AgentToolScopeOption>();
        foreach (var camera in await user.TrafficCameras.ListAsync(ct))
            options.Add(new(Value(camera.Id), camera.Name, !await AvailableAsync(camera, ct)));
        return options;
    }

    public override async Task<AgentToolResourceGrant<TrafficCameraSource>?> ResolveAsync(Guid ownerId, string value,
        CancellationToken ct)
    {
        if (ownerId != user.Id || ownerId == Guid.Empty || !TryParse(value, out var id))
            return null;
        var camera = (await user.TrafficCameras.ListAsync(ct)).SingleOrDefault(camera => camera.Id == id);
        return camera is not null && await AvailableAsync(camera, ct) ? new(new(id), Revision(ownerId, camera)) : null;
    }

    public override string Describe(TrafficCameraSource resource) => $"Traffic camera: {resource.CameraId}";

    internal static ITrafficSnapshotReader? Reader(IEnumerable<ITrafficSnapshotReader> readers, SavedTrafficCamera camera) =>
        readers.FirstOrDefault(reader => string.Equals(reader.Provider.Id, camera.Source, StringComparison.Ordinal));

    private async Task<bool> AvailableAsync(SavedTrafficCamera camera, CancellationToken ct) =>
        !camera.ResumeRequired && Reader(readers, camera) is { } reader && await user.Providers.IsEnabledAsync(reader.Provider.Id, ct);

    private static Guid Revision(Guid owner, SavedTrafficCamera camera)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"tayos.traffic.camera\n{owner:N}\n{Value(camera.Id)}\n{camera.Source}\n{camera.CameraId}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string Value(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static bool TryParse(string value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && Value(id) == value;
}

internal sealed record TrafficSnapshotArguments;

internal sealed record TrafficAttribution(string Text, string? Link);

/// <summary>
/// Status is <c>available</c> when a validated snapshot is cached, <c>unavailable</c> when it can't be shown and
/// <c>not-listed</c> when the provider no longer lists the camera. It says nothing about road conditions. <see cref="Image"/>
/// is set only for agents allowed to view camera images: <c>attached</c> when the snapshot is sent with the result,
/// <c>unavailable</c> when there's no snapshot to send and <c>unsupported</c> when it's outside the image limits.
/// </summary>
internal sealed record TrafficSnapshotResult(string Camera, string Status, DateTimeOffset CheckedAt, DateTimeOffset? CapturedAt,
    TrafficAttribution Attribution)
{
    private const int MaxName = 160;
    private const int MaxLink = 1024;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Image { get; init; }

    /// <summary>How to cite the attached image: the camera, its capture time and that conditions are interpreted from it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageCitation { get; init; }

    public static bool Valid(TrafficSnapshotResult result) => result.Camera.Length is > 0 and <= MaxName
        && result.Status is "available" or "unavailable" or "not-listed"
        && (result.Status == "available" || result.CapturedAt is null)
        && result.Attribution.Text.Length is > 0 and <= MaxName
        && (result.Attribution.Link is null || Link(result.Attribution.Link) == result.Attribution.Link)
        && result.Image is null or "attached" or "unavailable" or "unsupported"
        && (result.Image == "attached"
            ? result.Status == "available" && result.ImageCitation is { Length: > 0 and <= AgentToolImage.MaxCitationLength }
            : result.ImageCitation is null);

    internal static string Clean(string value) => AiJobReplies.Clean(value, MaxName);

    /// <summary>A credential-free public HTTPS link, or null.</summary>
    internal static string? Link(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsoluteUri.Length <= MaxLink ? uri.AbsoluteUri : null;
}

/// <summary>
/// Reads the bound camera's snapshot through the snapshot reader for its source. Status reads drop the image. Image reads,
/// for agents whose owner allowed camera images, take the validated bytes that reader already cached; nothing else is fetched.
/// </summary>
internal sealed class ReadTrafficSnapshot(IEnumerable<ITrafficSnapshotReader> readers, IEnumerable<ICachedImageReader> images,
    TimeProvider clock)
    : IAgentToolImageHandler<TrafficCameraSource, TrafficSnapshotArguments, TrafficSnapshotResult>
{
    private const int MaxCitedName = 80;

    public async Task<TrafficSnapshotResult> ReadAsync(AgentToolContext<TrafficCameraSource> context,
        TrafficSnapshotArguments arguments, CancellationToken ct) => (await ReadSnapshotAsync(context, ct)).Result;

    public async Task<AgentToolReply<TrafficSnapshotResult>> ReadWithImageAsync(AgentToolContext<TrafficCameraSource> context,
        TrafficSnapshotArguments arguments, CancellationToken ct)
    {
        var (result, snapshot, camera, reader) = await ReadSnapshotAsync(context, ct);
        if (result.Status != "available" || Cached(snapshot.ImageUrl) is not { } cached)
            return new(result with { Image = "unavailable" });
        if (cached.Bytes.Length > AgentToolImage.MaxBytes
            || !AgentToolImage.AllowedMediaTypes.Contains(cached.ContentType, StringComparer.Ordinal))
            return new(result with { Image = "unsupported" });

        // The camera and its provider are checked again before the image leaves this handler.
        await RequireCameraAsync(context, camera, reader, ct);
        var citation = Citation(camera.Name, result.CapturedAt, result.Attribution.Text);
        var image = new AgentToolImage(cached.Bytes, cached.ContentType, citation, result.Attribution.Link);
        return AgentToolImage.Valid(image)
            ? new(result with { Image = "attached", ImageCitation = citation }, image)
            : new(result with { Image = "unsupported" });
    }

    internal async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<TrafficCameraSource> context, CancellationToken ct)
    {
        var result = await ReadAsync(context, new(), ct);
        var text = result.Status switch
        {
            "available" => result.CapturedAt is { } captured
                ? $"Snapshot available, captured {Time(captured)} UTC."
                : "Snapshot available; the source didn't report a capture time.",
            "not-listed" => "The provider no longer lists this camera.",
            _ => "The snapshot is unavailable right now."
        };
        return [new(AgentExcerpts.Item($"traffic-camera:{context.Resource.CameraId}", $"Traffic camera: {result.Camera}",
            result.CapturedAt ?? result.CheckedAt, $"{text} {result.Attribution.Text}"), result.Attribution.Link)];
    }

    private async Task<(TrafficSnapshotResult Result, TrafficSnapshot Snapshot, SavedTrafficCamera Camera, ITrafficSnapshotReader Reader)>
        ReadSnapshotAsync(AgentToolContext<TrafficCameraSource> context, CancellationToken ct)
    {
        var (camera, reader) = await FindAsync(context, ct);
        TrafficSnapshot snapshot;
        try
        {
            snapshot = await reader.ReadAsync(context.User, camera.CameraId, ct);
        }
        catch (ProviderDisabledException)
        {
            throw new AgentToolAccessException();
        }

        var status = snapshot.State switch
        {
            TrafficSnapshotState.Available => "available",
            TrafficSnapshotState.NotListed => "not-listed",
            _ => "unavailable"
        };
        return (new(TrafficSnapshotResult.Clean(camera.Name), status, clock.GetUtcNow(),
            snapshot.State == TrafficSnapshotState.Available ? snapshot.CapturedAt : null,
            new(TrafficSnapshotResult.Clean(reader.Credit.Text), TrafficSnapshotResult.Link(reader.Credit.Link.AbsoluteUri))),
            snapshot, camera, reader);
    }

    private async Task<(SavedTrafficCamera Camera, ITrafficSnapshotReader Reader)> FindAsync(
        AgentToolContext<TrafficCameraSource> context, CancellationToken ct)
    {
        var camera = (await context.User.TrafficCameras.ListAsync(ct))
            .SingleOrDefault(camera => camera.Id == context.Resource.CameraId);
        return camera is null || camera.ResumeRequired || TrafficCameraScope.Reader(readers, camera) is not { } reader
            ? throw new AgentToolAccessException()
            : (camera, reader);
    }

    private async Task RequireCameraAsync(AgentToolContext<TrafficCameraSource> context, SavedTrafficCamera camera,
        ITrafficSnapshotReader reader, CancellationToken ct)
    {
        var (current, currentReader) = await FindAsync(context, ct);
        if (current != camera || currentReader != reader || !await context.User.Providers.IsEnabledAsync(reader.Provider.Id, ct))
            throw new AgentToolAccessException();
    }

    /// <summary>
    /// The cached image at the snapshot's same-origin <paramref name="url"/>, read from the one cache serving that path.
    /// Only an exact <c>{prefix}/{key}</c> path is read, and reading never fetches.
    /// </summary>
    private CachedImage? Cached(string? url)
    {
        var slash = url?.LastIndexOf('/') ?? -1;
        if (slash <= 0 || !Guid.TryParseExact(url.AsSpan(slash + 1), "D", out var key))
            return null;
        var prefix = url![..slash];
        return images.Where(cache => string.Equals(cache.RoutePrefix, prefix, StringComparison.Ordinal)).Take(2).ToArray()
            is [var cache] ? cache.Read(key) : null;
    }

    private static string Citation(string camera, DateTimeOffset? capturedAt, string credit)
    {
        var name = AiJobReplies.Clean(camera, MaxCitedName);
        var time = capturedAt is { } captured ? $"captured {Time(captured)} UTC" : "capture time not reported";
        return AiJobReplies.Clean($"Traffic camera {name}, snapshot {time}. {credit}. Conditions are interpreted from the image.",
            AgentToolImage.MaxCitationLength);
    }

    private static string Time(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

internal static class TrafficAgentTools
{
    internal const string Snapshot = "tayos.traffic.snapshot";
    internal const string ImageOptIn = "Let this agent view camera images";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTrafficAgentTools()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(ReadTrafficSnapshot)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            return builder.AddAgentImageTool<ReadTrafficSnapshot, TrafficCameraSource, TrafficSnapshotArguments, TrafficSnapshotResult>(
                Snapshot,
                "Read the snapshot status of the selected saved traffic camera: whether a current image is available and when it was captured. " +
                "The current snapshot image is attached only when the owner lets this agent view camera images; cite it with imageCitation. " +
                "The result itself doesn't describe road conditions.",
                ImageOptIn, _ => true, TrafficSnapshotResult.Valid,
                (reader, context, ct) => reader.ReadBriefingAsync(context, ct));
        }
    }
}

internal static class TrafficAgentScopes
{
    internal static void Set(ITayOsUser user, IServiceProvider services) =>
        user.SetAgentToolScope<TrafficCameraSource>(() =>
            new TrafficCameraScope(user, [.. services.GetServices<ITrafficSnapshotReader>()]));
}
