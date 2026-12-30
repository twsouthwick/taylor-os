using TayOs.Models;

namespace TayOs.Services;

public sealed record DashboardTheme(string Id, string Label)
{
    public const string DefaultId = "sage";
    public const int MaxIdLength = 16;

    public static IReadOnlyList<DashboardTheme> Choices { get; } = Array.AsReadOnly<DashboardTheme>(
        [new(DefaultId, "Sage"), new("system", "System"), new("paper", "Paper"), new("midnight", "Midnight"), new("violet", "Violet")]);

    public static bool IsAvailable(string? id) => Choices.Any(theme => theme.Id == id);
}

public sealed record DisplayPreferences(string Theme, TimeZoneInfo? TimeZone)
{
    public const int MaxTimeZoneIdLength = 128;

    public static IReadOnlyList<TimeZoneInfo> TimeZones { get; } = TimeZoneInfo.GetSystemTimeZones();
}

/// <summary>The owner's dashboard palette and optional display-only time zone.</summary>
public interface IUserDisplayPreferences
{
    static ChangeTopic Changed { get; } = new("display-preferences");

    Task<DisplayPreferences> GetAsync(CancellationToken ct);
    Task SetThemeAsync(string themeId, CancellationToken ct);
    Task SetTimeZoneAsync(string? zoneId, CancellationToken ct);
}

public sealed class UnknownDisplayPreferenceException(string message) : ArgumentException(message);
