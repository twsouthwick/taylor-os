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
    public ConnectionDetail AddAction => new("Choose traffic cameras",
        [new OwnedConnectionControl<TrafficCamerasSettingsTab>("choose-cameras", new(ConnectionDetailKind.Add))]);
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
            camera.CatalogId is not null ? data.ProviderName ?? "Saved camera" : "Saved camera",
            Attention(camera, data.ProviderName)))]);
    }

    internal static ConnectionAttention? Attention(TrafficCameraRow camera, string? providerName) =>
        camera.ResumeRequired ? new("Paused", "Resume this camera to see its snapshots.")
        : camera.NoLongerListed ? new($"No longer listed by {providerName}", "The camera is no longer in the catalog.")
        : null;
}
