using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

public sealed class TrafficConnections : IConnectionGroup
{
    public string Id => TrafficCamerasSection.SectionId;
    public string Title => "Traffic cameras";
    public string Icon => "◉";
    public IReadOnlyList<ChangeTopic> ChangeTopics => [ITrafficCameras.Changed, IUserProviders.Changed];
    public bool ClaimsService(IntegrationProvider provider) =>
        provider.Capabilities.Contains(typeof(ITrafficCameraCatalog)) ||
        provider.SetupCapabilities.Contains(typeof(ITrafficCameraCatalog));
    public ConnectionDetail AddAction => new("Choose traffic cameras",
        [new OwnedConnectionControl<TrafficCamerasSettingsTab>("choose-cameras", new(ConnectionDetailKind.Add))]);
    public string AddDescription => "See snapshots from cameras along your routes.";
    public ConnectionDetail GroupDetail => new("Camera catalog",
        [new OwnedConnectionControl<TrafficCamerasSettingsTab>("camera-catalog", new(ConnectionDetailKind.Group))]);
    public IReadOnlyList<PaneControl> RowDetail(string itemId) =>
        [new OwnedConnectionControl<TrafficCamerasSettingsTab>($"camera-{itemId}", new(ConnectionDetailKind.Row, itemId))];

    // Choosing cameras searches and browses the catalog, which needs the room.
    public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
        selection.Kind == ConnectionDetailKind.Row ? PaneDetailPresentation.Sheet : PaneDetailPresentation.TallSheet;

    public async Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct)
    {
        var data = await user.Features.GetRequiredFeature<ITrafficSettingsInputs>().ReadAsync(ct);
        return ConnectionGroupRows.Saved([.. data.Cameras.Select(camera => new ConnectionRow(
            camera.Id.ToString(CultureInfo.InvariantCulture), camera.Name,
            camera.SourceName ?? "Saved camera", Attention(camera, data.Source(camera.Source))))]);
    }

    internal static ConnectionAttention? Attention(TrafficCameraRow camera, TrafficSource? source) =>
        camera.SourceName is null ? new("Source unavailable", "No camera provider on this server serves this camera. Remove it.")
        : source is { Enabled: false } ? new("Source unavailable", $"Manage {source.Name} to restore snapshots for this camera.")
        : camera.ResumeRequired ? new("Paused", "Resume this camera to see its snapshots.")
        : camera.NoLongerListed ? new($"No longer listed by {camera.SourceName}", "The camera is no longer in the catalog.")
        : null;
}
