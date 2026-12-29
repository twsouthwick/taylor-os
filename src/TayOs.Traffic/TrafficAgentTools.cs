using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
/// <c>not-listed</c> when the provider no longer lists the camera. It carries no image and says nothing about road conditions.
/// </summary>
internal sealed record TrafficSnapshotResult(string Camera, string Status, DateTimeOffset CheckedAt, DateTimeOffset? CapturedAt,
    TrafficAttribution Attribution)
{
    private const int MaxName = 160;
    private const int MaxLink = 1024;

    public static bool Valid(TrafficSnapshotResult result) => result.Camera.Length is > 0 and <= MaxName
        && result.Status is "available" or "unavailable" or "not-listed"
        && (result.Status == "available" || result.CapturedAt is null)
        && result.Attribution.Text.Length is > 0 and <= MaxName
        && (result.Attribution.Link is null || Link(result.Attribution.Link) == result.Attribution.Link);

    internal static string Clean(string value) => AiJobReplies.Clean(value, MaxName);

    /// <summary>A credential-free public HTTPS link, or null.</summary>
    internal static string? Link(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsoluteUri.Length <= MaxLink ? uri.AbsoluteUri : null;
}

/// <summary>Reads the bound camera's snapshot status through the snapshot reader for its source, dropping the image.</summary>
internal sealed class ReadTrafficSnapshot(IEnumerable<ITrafficSnapshotReader> readers, TimeProvider clock)
    : IAgentToolHandler<TrafficCameraSource, TrafficSnapshotArguments, TrafficSnapshotResult>
{
    public async Task<TrafficSnapshotResult> ReadAsync(AgentToolContext<TrafficCameraSource> context,
        TrafficSnapshotArguments arguments, CancellationToken ct)
    {
        var camera = (await context.User.TrafficCameras.ListAsync(ct))
            .SingleOrDefault(camera => camera.Id == context.Resource.CameraId);
        if (camera is null || camera.ResumeRequired || TrafficCameraScope.Reader(readers, camera) is not { } reader)
            throw new AgentToolAccessException();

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
        return new(TrafficSnapshotResult.Clean(camera.Name), status, clock.GetUtcNow(),
            snapshot.State == TrafficSnapshotState.Available ? snapshot.CapturedAt : null,
            new(TrafficSnapshotResult.Clean(reader.Credit.Text), TrafficSnapshotResult.Link(reader.Credit.Link.AbsoluteUri)));
    }

    internal async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<TrafficCameraSource> context, CancellationToken ct)
    {
        var result = await ReadAsync(context, new(), ct);
        var text = result.Status switch
        {
            "available" => result.CapturedAt is { } captured
                ? $"Snapshot available, captured {captured.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC."
                : "Snapshot available; the source didn't report a capture time.",
            "not-listed" => "The provider no longer lists this camera.",
            _ => "The snapshot is unavailable right now."
        };
        return [new(AgentExcerpts.Item($"traffic-camera:{context.Resource.CameraId}", $"Traffic camera: {result.Camera}",
            result.CapturedAt ?? result.CheckedAt, $"{text} {result.Attribution.Text}"), result.Attribution.Link)];
    }
}

internal static class TrafficAgentTools
{
    internal const string Snapshot = "tayos.traffic.snapshot";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTrafficAgentTools()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(ReadTrafficSnapshot)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            return builder.AddAgentTool<ReadTrafficSnapshot, TrafficCameraSource, TrafficSnapshotArguments, TrafficSnapshotResult>(
                Snapshot,
                "Read the snapshot status of the selected saved traffic camera: whether a current image is available and when it was captured. It returns no image and doesn't describe road conditions.",
                _ => true, TrafficSnapshotResult.Valid,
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
