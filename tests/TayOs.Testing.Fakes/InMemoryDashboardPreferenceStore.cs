using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>Owner-keyed saved dashboard preferences for unit tests. A single lock stands in for the owner lock.</summary>
public sealed class InMemoryDashboardPreferenceStore : IDashboardPreferenceStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, SavedDashboardPreferences> _saved = [];

    /// <summary>Saves preferences without running the preference rules, such as a value a later release no longer offers.</summary>
    public void Seed(Guid ownerId, SavedDashboardPreferences preferences)
    {
        lock (_gate)
            _saved[ownerId] = preferences;
    }

    /// <summary>The owner's saved preferences, or null when nothing was ever saved.</summary>
    public SavedDashboardPreferences? Saved(Guid ownerId)
    {
        lock (_gate)
            return _saved.GetValueOrDefault(ownerId);
    }

    public Task<SavedDashboardPreferences> ReadAsync(ITayOsUser user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Saved(user.Id) ?? SavedDashboardPreferences.None);
    }

    public Task<bool> UpdateAsync(ITayOsUser user, Func<SavedDashboardPreferences, SavedDashboardPreferences?> update,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (update(_saved.GetValueOrDefault(user.Id) ?? SavedDashboardPreferences.None) is not { } next)
                return Task.FromResult(false);
            _saved[user.Id] = next;
            return Task.FromResult(true);
        }
    }
}
