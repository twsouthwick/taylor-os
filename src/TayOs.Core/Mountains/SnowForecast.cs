namespace TayOs.Mountains;

/// <summary>Reads forecast snowfall at a saved resort. Amounts are snow depth, not water equivalent.</summary>
public interface ISnowForecastFeature
{
    SnowForecastCredit Credit { get; }
    Task<SnowForecast?> ReadAsync(CancellationToken ct);
}

public sealed record SnowForecastCredit(string Name, Uri ForecastLink);

/// <summary>
/// Forecast snowfall in centimetres and snow level in metres. Null amounts indicate missing data, not zero.
/// <paramref name="AsOf"/> is the provider's issue time, or retrieval time when no issue time is published.
/// <paramref name="ForecastFrom"/> is the start of the rolling windows.
/// </summary>
public sealed record SnowForecast(DateTimeOffset AsOf, DateTimeOffset ForecastFrom, DateTimeOffset ValidUntil,
    double? Next24Hours, double? Next72Hours, IReadOnlyList<SnowForecastDay> Days, double? SnowLevel);

public sealed record SnowForecastDay(DateOnly Date, double? Centimetres);

/// <summary>The provider could not retrieve or interpret this resort's snow forecast.</summary>
public sealed class SnowForecastUnavailableException() : Exception("The snow forecast is temporarily unavailable.");
