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

/// <summary>A backcountry forecast for a zone, not an assessment of terrain at the resort.</summary>
public sealed record AvalancheDanger(string Zone, string Center, AvalancheDangerLevel Level, DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo, bool HasWarning, Uri Forecast, AvalancheCredit Credit)
{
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
