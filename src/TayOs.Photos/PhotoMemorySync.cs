using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Photos;

/// <summary>
/// Saves one account's "On this day" memories for the owner's current date. Under one grant, the provider is read at most
/// once per date after a successful, throttled or rejected read; after the server was unavailable, it's read again the same
/// day once <see cref="RetryAfterUnavailable"/> has passed. A reconnect gives the account a new grant, so it can be read again.
/// </summary>
internal sealed class PhotoMemorySync(TimeProvider clock, IOwnerChangePublisher changes) : IJobHandler<DashboardJobPayload>
{
    /// <summary>How long after an unavailable server a sync tries the same date again.</summary>
    internal static readonly TimeSpan RetryAfterUnavailable = TimeSpan.FromHours(6);

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var store = UserPhotos.Of(context.User).Store;
        var alias = context.Connection?.Alias ?? throw ConnectionChanged();
        var account = (await store.ReadAccountsAsync(ct)).FirstOrDefault(account => account.Alias == alias) ?? throw Unavailable();
        var today = await PhotoDates.TodayAsync(context.User, clock, ct);
        if ((await store.ReadSourcesAsync(ct)).FirstOrDefault(source => source.Alias == alias) is { } last && !CanRead(last, today))
            return new(new([], [], 1, 0), "Memories were already checked today.");

        var lease = context.Job.Lease;
        var fence = new PhotoJobFence(lease.OwnerId, lease.JobId, lease.Token);
        var (bound, binding) = await context.User.BindAccountAsync(alias, account.Revision, ct);
        switch (binding)
        {
            case AccountGrantBindingStatus.GrantMissing:
                throw Unavailable();
            case AccountGrantBindingStatus.RevisionChanged:
                throw ConnectionChanged();
            case AccountGrantBindingStatus.ReconnectRequired:
                await MarkAsync(PhotoMemoryStatus.Reconnect);
                throw Reconnect();
            case AccountGrantBindingStatus.ProviderUnavailable:
                await MarkAsync(PhotoMemoryStatus.Unavailable);
                throw Unavailable();
        }
        if (bound?.Alias != alias || bound.Features.Get<IPhotoMemoriesFeature>() is not { } feature)
            throw ConnectionChanged();

        IReadOnlyList<PhotoMemory> memories;
        try
        {
            memories = Clean(await feature.ReadOnThisDayAsync(today, ct), today);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await MarkAsync(PhotoMemoryStatus.Reconnect);
            throw Reconnect();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.Throttled)
        {
            await MarkAsync(PhotoMemoryStatus.Throttled);
            throw new JobFailedException("photos_throttled", "The photo server asked Taylor OS to slow down. Memories will be checked again tomorrow.");
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // Provider exceptions can contain private response data. Do not attach them to job failures.
            context.Log.LogWarning("Photo memories sync failed ({FailureType}).", ex.GetType().Name);
            await MarkAsync(PhotoMemoryStatus.Unavailable);
            throw new JobFailedException("photos_unavailable", "Memories couldn't be read. They'll be checked again in a few hours.");
        }

        Check(await store.RecordMemoriesAsync(alias, account.Revision, fence, today, clock.GetUtcNow(), memories, ct));
        changes.Publish(context.User.Id, PhotosChangeTopics.Memories(alias));
        return new(new([], [], 1, 0), "Memories synced.");

        async Task MarkAsync(PhotoMemoryStatus status)
        {
            Check(await store.MarkStatusAsync(alias, account.Revision, fence, today, clock.GetUtcNow(), status, ct));
            changes.Publish(context.User.Id, PhotosChangeTopics.Memories(alias));
        }

        void Check(PhotoRecordResult result)
        {
            if (result == PhotoRecordResult.LeaseLost)
                throw new OperationCanceledException("The memories sync lost its job lease.", ct);
            if (result == PhotoRecordResult.SourceChanged)
                throw ConnectionChanged();
        }
    }

    /// <summary>Whether <paramref name="last"/>, the account's latest attempt under its current grant, allows reading
    /// <paramref name="today"/>.</summary>
    private bool CanRead(PhotoMemorySource last, DateOnly today) =>
        last.AttemptedFor != today
        || (last.Status == PhotoMemoryStatus.Unavailable && clock.GetUtcNow() - last.AttemptedAt >= RetryAfterUnavailable);

    /// <summary>Keeps only earlier years with valid photos, newest first, within the per-account limits.</summary>
    internal static IReadOnlyList<PhotoMemory> Clean(IReadOnlyList<PhotoMemory> memories, DateOnly today) =>
        [.. memories.Where(memory => memory.Year is >= PhotoMemoryLimits.MinYear and <= PhotoMemoryLimits.MaxYear && memory.Year < today.Year)
            .GroupBy(memory => memory.Year)
            .Select(year => new PhotoMemory(year.Key, [.. year.SelectMany(memory => memory.Photos ?? [])
                .Where(photo => photo is not null && PhotoMemoryLimits.IsValid(photo))
                .DistinctBy(photo => photo.Key, StringComparer.Ordinal).Take(PhotoMemoryLimits.MaxPhotosPerYear)]))
            .Where(memory => memory.Photos.Count > 0)
            .OrderByDescending(memory => memory.Year).Take(PhotoMemoryLimits.MaxYears)];

    private static JobFailedException ConnectionChanged() =>
        new("photos_source_changed", "The Photos connection changed. Queue a new sync.");

    private static JobFailedException Unavailable() =>
        new("photos_unavailable", "The Photos source is unavailable.");

    private static JobReconnectException Reconnect() =>
        new("The photo server rejected the saved credentials. Update them in Accounts to sync memories.", "photos_reconnect");
}

internal sealed class PhotoMemorySyncAdmission(IConnectedAccountState accounts, IJobStateStore jobs) : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => PhotosJobKinds.SyncMemories;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.ConnectionAlias is not { } alias
            || await PhotoMemoryStore.ReadableAccounts(accounts, db).SingleOrDefaultAsync(account => account.Alias == alias, ct) is not { } state
            || (await user.BindAccountAsync(alias, state.Revision, ct)).Account?.Features.Get<IPhotoMemoriesFeature>() is null)
            throw new InvalidOperationException("Select an owned account with Photos read access.");
        return new(alias);
    }

    public Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var readable = PhotoMemoryStore.ReadableAccounts(accounts, db);
        return jobs.Query(db).AnyAsync(job => job.Id == originalJobId &&
            readable.Any(account => account.Alias == job.ConnectionAlias), ct);
    }
}

internal static class PhotoDates
{
    /// <summary>The owner's current date in their display time zone, or in UTC when they haven't chosen one.</summary>
    public static async Task<DateOnly> TodayAsync(ITayOsUser user, TimeProvider clock, CancellationToken ct)
    {
        var zone = user.Features.Get<IUserDisplayPreferences>() is { } preferences
            ? (await preferences.GetAsync(ct)).TimeZone ?? TimeZoneInfo.Utc
            : TimeZoneInfo.Utc;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
    }
}
