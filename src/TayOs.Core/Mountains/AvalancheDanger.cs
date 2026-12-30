namespace TayOs.Mountains;

public enum AvalancheDangerLevel
{
    NoRating = 0,
    Low = 1,
    Moderate = 2,
    Considerable = 3,
    High = 4,
    Extreme = 5,
}

public sealed record AvalancheCredit(string Text, Uri Link);

/// <summary>An avalanche warning issued for the zone, with its own validity when the source gives one.</summary>
public sealed record AvalancheWarning(DateTimeOffset? From, DateTimeOffset? To);

/// <summary>A backcountry forecast for a zone, not an assessment of terrain at the resort.</summary>
public sealed record AvalancheDanger(string Zone, string Center, AvalancheDangerLevel Level, DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo, AvalancheWarning? Warning, Uri Forecast, AvalancheCredit Credit)
{
    /// <summary>
    /// Whether <see cref="Forecast"/> is the issuing center's site because the zone has no verified forecast link. Such a
    /// zone carries no rating.
    /// </summary>
    public bool LinksToCenterSite { get; init; }

    /// <summary>The source publishes this as its highest rating for the entire forecast area.</summary>
    public bool IsAreaHighestRating { get; init; }

    public (string Label, string Color) Scale => Level switch
    {
        AvalancheDangerLevel.Low => ("1 - Low", "#55b64f"),
        AvalancheDangerLevel.Moderate => ("2 - Moderate", "#f4e500"),
        AvalancheDangerLevel.Considerable => ("3 - Considerable", "#ff9933"),
        AvalancheDangerLevel.High => ("4 - High", "#ff0000"),
        AvalancheDangerLevel.Extreme => ("5 - Extreme", "#000000"),
        _ => ("No rating", "#888888"),
    };

    public bool IsStale(DateTimeOffset now) => ValidTo is { } end && now >= end;

    public bool IsCurrent(DateTimeOffset now) =>
        ValidFrom is { } start && ValidTo is { } end && now >= start && now < end;

    /// <summary>Whether the warning is in force, using its own dates and the forecast's where the warning gives none.</summary>
    public bool IsWarningActive(DateTimeOffset now) => Warning is { } warning
        && (warning.From ?? ValidFrom) is { } start && (warning.To ?? ValidTo) is { } end && now >= start && now < end;

    /// <summary>The times when this report's displayed status changes.</summary>
    public IEnumerable<DateTimeOffset> Transitions =>
        new[] { ValidFrom, ValidTo, Warning?.From, Warning?.To }.OfType<DateTimeOffset>();
}

/// <summary>One opt-in source of resort zone forecasts, keyed by its provider ID on the resort's features.</summary>
public interface IAvalancheDangerFeature
{
    /// <summary>Returns every matching zone, including shared boundaries. An empty list means no report or provider disabled.</summary>
    /// <exception cref="AvalancheDangerUnavailableException">No forecast catalog could be read.</exception>
    Task<IReadOnlyList<AvalancheDanger>> ReadAsync(CancellationToken ct);
}

public sealed class AvalancheDangerUnavailableException()
    : Exception("The avalanche forecast catalog is temporarily unavailable.");
