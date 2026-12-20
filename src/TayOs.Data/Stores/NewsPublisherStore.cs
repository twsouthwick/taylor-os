using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

/// <summary>A publisher the owner added to their supported sign-in list. Its values are already validated.</summary>
/// <param name="NavigationOrigins">Other HTTPS sign-in origins, such as an identity provider, excluding <paramref name="Origin"/>.</param>
internal sealed record NewsPublisherEntry(string Id, string Name, string Origin, string SignInUrl,
    IReadOnlyList<string> NavigationOrigins);

internal enum NewsPublisherChange { Saved, Missing, DuplicateOrigin, Limit }

internal interface INewsPublisherEntries
{
    Task<List<NewsPublisherEntry>> ListAsync(CancellationToken ct);
    Task<NewsPublisherChange> AddAsync(NewsPublisherEntry entry, CancellationToken ct);
    Task<NewsPublisherChange> UpdateAsync(NewsPublisherEntry entry, CancellationToken ct);
    Task<bool> RemoveAsync(string publisherId, CancellationToken ct);
}

/// <summary>
/// Owner-scoped publishers added at runtime. Callers validate entries with the same rules as configured publishers
/// before saving them.
/// </summary>
internal sealed class NewsPublisherStore(IUserDbContextFactory contexts, TimeProvider time) : INewsPublisherEntries
{
    internal const int MaxPublishers = 25;

    public Task<List<NewsPublisherEntry>> ListAsync(CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreatePlatformDbContextAsync(ct);
            var rows = await db.NewsPublishers.AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.PublisherId)
                .ToListAsync(ct);
            return rows.Select(row => new NewsPublisherEntry(row.PublisherId, row.Name, row.Origin, row.SignInUrl,
                row.NavigationOrigins)).ToList();
        });

    public Task<NewsPublisherChange> AddAsync(NewsPublisherEntry entry, CancellationToken ct) =>
        ChangeAsync(async db =>
        {
            if (await db.NewsPublishers.AnyAsync(row => row.Origin == entry.Origin, ct))
            {
                return NewsPublisherChange.DuplicateOrigin;
            }
            if (await db.NewsPublishers.CountAsync(ct) >= MaxPublishers)
            {
                return NewsPublisherChange.Limit;
            }
            var record = new NewsPublisherRecord
            {
                PublisherId = entry.Id, Name = entry.Name, Origin = entry.Origin, SignInUrl = entry.SignInUrl
            };
            Apply(record, entry);
            db.NewsPublishers.Add(record);
            return NewsPublisherChange.Saved;
        }, ct);

    public Task<NewsPublisherChange> UpdateAsync(NewsPublisherEntry entry, CancellationToken ct) =>
        ChangeAsync(async db =>
        {
            var record = await db.NewsPublishers.SingleOrDefaultAsync(row => row.PublisherId == entry.Id, ct);
            if (record is null)
            {
                return NewsPublisherChange.Missing;
            }
            if (record.Origin != entry.Origin)
            {
                if (await db.NewsPublishers.AnyAsync(row => row.PublisherId != entry.Id && row.Origin == entry.Origin, ct))
                {
                    return NewsPublisherChange.DuplicateOrigin;
                }
            }
            Apply(record, entry);
            return NewsPublisherChange.Saved;
        }, ct);

    public async Task<bool> RemoveAsync(string publisherId, CancellationToken ct) =>
        await ChangeAsync(async db =>
        {
            var record = await db.NewsPublishers.SingleOrDefaultAsync(row => row.PublisherId == publisherId, ct);
            if (record is null)
            {
                return NewsPublisherChange.Missing;
            }
            db.NewsPublishers.Remove(record);
            return NewsPublisherChange.Saved;
        }, ct) == NewsPublisherChange.Saved;

    private void Apply(NewsPublisherRecord record, NewsPublisherEntry entry)
    {
        record.Name = entry.Name;
        record.Origin = entry.Origin;
        record.SignInUrl = entry.SignInUrl;
        record.NavigationOrigins = [.. entry.NavigationOrigins];
        record.UpdatedAtUtc = time.GetUtcNow();
    }

    private Task<NewsPublisherChange> ChangeAsync(Func<TayOsDbContext, Task<NewsPublisherChange>> change,
        CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreatePlatformDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.LockUserAsync(ct);
            var result = await change(db);
            if (result != NewsPublisherChange.Saved)
            {
                return result;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });
}
