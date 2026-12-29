namespace TayOs.Mountains;

/// <summary>
/// Measured snow on the ground at a snow station near a saved resort. A provider adds it only to resorts with a station in
/// range, and the station is chosen when the resort is built.
/// </summary>
public interface ISnowDepthFeature
{
    /// <summary>The station the measurements come from.</summary>
    SnowStation Station { get; }

    /// <summary>The data source to credit, such as "USDA NRCS SNOTEL", shown linking to <see cref="SnowStation.Link"/>.</summary>
    string Attribution { get; }

    /// <exception cref="SnowDepthUnavailableException">The station's measurements can't be read and none are cached.</exception>
    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner has turned off the provider.</exception>
    Task<SnowDepthReport> ReadSnowDepthAsync(CancellationToken ct);
}

/// <summary>
/// A snow station. <paramref name="Elevation"/> is in metres and <paramref name="Distance"/> is the distance from the resort
/// in metres. <paramref name="Link"/> is the station's page at its source.
/// </summary>
public sealed record SnowStation(string Name, double Elevation, double Distance, Uri Link);

/// <summary>
/// The station's latest daily measurements, from <paramref name="ObservedOn"/>, the station's latest reported day. Depths and
/// changes are in centimetres, and the snow water equivalent is in millimetres. A value is null when the station didn't
/// report it or flagged it, so missing data never reads as zero. Changes compare the latest depth with the depth one and
/// seven days earlier.
/// </summary>
public sealed record SnowDepthReport(DateOnly? ObservedOn, double? Depth, double? WaterEquivalent, double? DepthChange24Hours,
    double? DepthChange7Days);

public sealed class SnowDepthUnavailableException() : Exception("Snow depth is temporarily unavailable.");

/// <summary>
/// Added instead of <see cref="ISnowDepthFeature"/> to a resort the provider might cover when the owner hasn't turned the
/// provider on. The provider makes no requests for the owner until they do; the Ski pane offers a link to turn it on.
/// </summary>
public interface ISnowDepthSetup
{
    /// <summary>The service ID used by Settings › Connections.</summary>
    string ProviderId { get; }

    /// <summary>The provider's display name.</summary>
    string ProviderName { get; }
}
