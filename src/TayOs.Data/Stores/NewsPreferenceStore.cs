using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.News;

/// <summary>Owner-scoped News topic and source preferences. They change how What matters ranks, not what refreshes.</summary>
internal sealed class NewsPreferenceStore(OwnerScopedDbContextFactory contexts, TimeProvider time)
{
    public Task<List<NewsPreference>> ListAsync(Guid owner, CancellationToken ct) => WithDatabaseAsync(owner, ct, db =>
        db.NewsPreferences.AsNoTracking().OrderBy(preference => preference.Kind).ThenBy(preference => preference.Value)
            .Select(preference => new NewsPreference(preference.Kind, preference.Value, preference.Weight)).ToListAsync(ct));

    /// <summary>Boosts or mutes a topic or source, or clears it when <paramref name="weight"/> is null.</summary>
    /// <returns>False when the owner already has <see cref="NewsPreferences.MaxPreferences"/> other preferences.</returns>
    public Task<bool> SetAsync(Guid owner, NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight,
        CancellationToken ct)
    {
        var normalized = NewsPreferences.Normalize(kind, value)
            ?? throw new ArgumentException(kind == NewsPreferenceKind.Topic
                ? $"Enter a topic of up to {NewsPreferences.MaxTopicLength} characters."
                : "Enter a publisher host such as example.com.", nameof(value));
        return WithDatabaseAsync(owner, ct, async db =>
        {
            if (weight is not { } newWeight)
            {
                await db.NewsPreferences.Where(preference => preference.Kind == kind && preference.Value == normalized)
                    .ExecuteDeleteAsync(ct);
                return true;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
            var existing = await db.NewsPreferences.SingleOrDefaultAsync(
                preference => preference.Kind == kind && preference.Value == normalized, ct);
            if (existing is null)
            {
                if (await db.NewsPreferences.CountAsync(ct) >= NewsPreferences.MaxPreferences)
                {
                    return false;
                }
                existing = new NewsPreferenceRecord { OwnerId = owner, Kind = kind, Value = normalized };
                db.NewsPreferences.Add(existing);
            }
            existing.Weight = newWeight;
            existing.UpdatedAtUtc = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        });
    }

    public Task<int> ResetAsync(Guid owner, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => db.NewsPreferences.ExecuteDeleteAsync(ct));

    private Task<T> WithDatabaseAsync<T>(Guid owner, CancellationToken ct, Func<TayOsDbContext, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            return await operation(db);
        });
}
