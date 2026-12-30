namespace TayOs.Services;

/// <summary>A user's saved dashboard preferences as stored. Each value is null when nothing is saved for it.</summary>
public sealed record SavedDashboardPreferences(string? DesignStyle, string? Theme, string? DisplayTimeZone)
{
    public static SavedDashboardPreferences None { get; } = new(null, null, null);
}

/// <summary>The saved dashboard preferences of the user each call names.</summary>
public interface IDashboardPreferenceStore
{
    /// <summary>The saved preferences, or <see cref="SavedDashboardPreferences.None"/> when nothing is saved.</summary>
    Task<SavedDashboardPreferences> ReadAsync(ITayOsUser user, CancellationToken ct);

    /// <summary>
    /// Under the owner lock, passes the saved preferences to <paramref name="update"/> and saves and commits what it returns.
    /// When it returns null, nothing is saved. Returns whether anything was saved.
    /// </summary>
    Task<bool> UpdateAsync(ITayOsUser user, Func<SavedDashboardPreferences, SavedDashboardPreferences?> update,
        CancellationToken ct);
}
