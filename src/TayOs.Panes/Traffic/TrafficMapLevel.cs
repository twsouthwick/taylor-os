using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

internal sealed record TrafficMapLevel(IReadOnlyList<TrafficMapMarker> Markers,
    IReadOnlyList<(double X, double Y, double Width)> Outlines, string Label)
{
    public static TrafficMapLevel Create(IReadOnlyList<TrafficCameraListing> cameras, bool zoomed = false)
    {
        var locations = cameras.Where(camera => camera.Location is { IsValid: true })
            .GroupBy(camera =>
            {
                var (latitude, longitude) = camera.Location.GetValueOrDefault();
                return (Latitude: latitude, Longitude: longitude == 180 ? -180 : longitude);
            }).ToArray();
        if (locations.Length == 0)
            return new([], [], "");

        var projection = new MapProjection(locations.Select(location => location.Key).ToArray(),
            minimumWidth: zoomed ? 0.00001 : 0.01);
        var markers = projection.Groups(locations, location => location.Key).Select(group =>
            new TrafficMapMarker(group.X, group.Y, [.. group.Items.SelectMany(location => location)],
                group.Items.Count > 1 && (!zoomed || group.Items.Count < locations.Length))).ToArray();
        // The local world outline has no street-level detail and would be too large to render at close zoom.
        var outlines = projection.Outlines().Where(outline => outline.Width <= 4_800).ToArray();
        return new(markers, outlines, zoomed ? $"Cameras near {cameras[0].Name}" : "All located cameras");
    }
}
