using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Home;

/// <summary>Reads the current state of each allowlisted entity on one account, one entity at a time.</summary>
internal sealed class HomeRefresh(TimeProvider clock, IOwnerChangePublisher changes) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var store = UserHome.Of(context.User).Store;
        var alias = context.Connection?.Alias ?? throw ConnectionChanged();
        var account = (await store.ReadAccountsAsync(ct)).FirstOrDefault(account => account.Alias == alias)
            ?? throw Unavailable();
        var lease = context.Job.Lease;
        var fence = new HomeJobFence(lease.OwnerId, lease.JobId, lease.Token);
        var (bound, binding) = await context.User.BindAccountAsync(alias, account.Revision, ct);
        switch (binding)
        {
            case AccountGrantBindingStatus.GrantMissing:
                throw Unavailable();
            case AccountGrantBindingStatus.RevisionChanged:
                throw ConnectionChanged();
            case AccountGrantBindingStatus.ReconnectRequired:
                await MarkAsync(HomeSourceStatus.Reconnect);
                throw Reconnect();
            case AccountGrantBindingStatus.ProviderUnavailable:
                await MarkAsync(HomeSourceStatus.Unavailable);
                throw Unavailable();
        }
        if (bound?.Alias != alias || bound.Features.Get<IHomeStateReader>() is not { } reader)
            throw ConnectionChanged();

        var entities = await store.ReadEntitiesAsync(alias, ct);
        var records = new List<HomeStateRecord>(entities.Count);
        try
        {
            foreach (var entity in entities)
                records.Add(new(entity.EntityId, Protect(entity, await reader.ReadAsync(entity.EntityId, ct)), clock.GetUtcNow()));
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await MarkAsync(HomeSourceStatus.Reconnect);
            throw Reconnect();
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // Provider exceptions can contain private response data. Do not attach them to job failures.
            context.Log.LogWarning("Home refresh failed ({FailureType}).", ex.GetType().Name);
            await MarkAsync(HomeSourceStatus.Unavailable);
            throw new JobFailedException("home_unavailable", "Home Assistant couldn't be reached. The last readings were kept.");
        }

        Check(await store.RecordStatesAsync(alias, account.Revision, fence, records, ct));
        if (bound.Features.Get<IHomeAreaReader>() is { } areas && AreasDue(entities))
            await RecordAreasAsync(areas);
        changes.Publish(context.User.Id, HomeChangeTopics.Entities(alias));
        return new(new([], [], 1, 0), "Home refreshed.");

        // A failed lookup keeps each entity's last area, waits an hour like a successful one, and never fails the refresh.
        // Only the failure type is logged.
        async Task RecordAreasAsync(IHomeAreaReader reader)
        {
            IReadOnlyDictionary<string, string> found;
            try
            {
                found = await reader.ReadAreasAsync([.. entities.Select(entity => entity.EntityId)], ct);
            }
            catch (Exception ex) when (ex is not ProviderDisabledException &&
                (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                context.Log.LogWarning("Home area lookup failed ({FailureType}).", ex.GetType().Name);
                Check(await store.RecordAreasAsync(alias, account.Revision, fence, null, clock.GetUtcNow(), ct));
                return;
            }
            Check(await store.RecordAreasAsync(alias, account.Revision, fence,
                entities.ToDictionary(entity => entity.EntityId,
                    entity => HomeText.Clean(found.GetValueOrDefault(entity.EntityId), HomeLimits.MaxAreaLength), StringComparer.Ordinal),
                clock.GetUtcNow(), ct));
        }

        async Task MarkAsync(HomeSourceStatus status)
        {
            Check(await store.MarkStatusAsync(alias, account.Revision, fence, status, ct));
            changes.Publish(context.User.Id, HomeChangeTopics.Entities(alias));
        }

        void Check(HomeRecordResult result)
        {
            if (result == HomeRecordResult.LeaseLost)
                throw new OperationCanceledException("The Home refresh lost its job lease.", ct);
            if (result == HomeRecordResult.SourceChanged)
                throw ConnectionChanged();
        }
    }

    /// <summary>
    /// Areas are due when any entity's is unchecked or an hour old. The owner's Refresh clears the check when it's queued.
    /// </summary>
    private bool AreasDue(IReadOnlyList<HomeEntity> entities)
    {
        var now = clock.GetUtcNow();
        return entities.Any(entity => entity.AreaCheckedAt is not { } checkedAt || now - checkedAt >= HomeLimits.AreaCheckInterval);
    }

    /// <summary>
    /// Keeps only what the pane may show. A presence entity keeps only Home, Away or Unavailable, whatever the provider
    /// returned, and a camera keeps only its state.
    /// </summary>
    internal static HomeEntityReading Protect(HomeEntity entity, HomeEntityReading reading)
    {
        if (reading.Kind is HomeReadingKind.Home or HomeReadingKind.Away)
            return new(reading.Kind);
        if (entity.Sensitivity == HomeEntitySensitivity.Presence || reading.Kind == HomeReadingKind.Unavailable
            || HomeText.Clean(reading.Value, HomeLimits.MaxValueLength) is not { } value)
            return HomeEntityReading.Unavailable;
        return entity.Sensitivity == HomeEntitySensitivity.Camera
            ? new(HomeReadingKind.Value, value, null, reading.LastChanged)
            : new(HomeReadingKind.Value, value, HomeText.Clean(reading.Unit, HomeLimits.MaxUnitLength), reading.LastChanged);
    }

    private static JobFailedException ConnectionChanged() =>
        new("home_source_changed", "The Home Assistant connection changed. Queue a new refresh.");

    private static JobFailedException Unavailable() =>
        new("home_unavailable", "Home Assistant is unavailable.");

    private static JobReconnectException Reconnect() =>
        new("Home Assistant rejected the saved access token. Update it in Accounts to refresh Home.", "home_reconnect");
}

internal sealed class HomeRefreshAdmission(IConnectedAccountState accounts, IJobStateStore jobs) : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => HomeJobKinds.Refresh;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.ConnectionAlias is not { } alias
            || await Readable(accounts, db).SingleOrDefaultAsync(account => account.Alias == alias, ct) is not { } state
            || (await user.BindAccountAsync(alias, state.Revision, ct)).Account?.Features.Get<IHomeStateReader>() is null)
            throw new InvalidOperationException("Select an owned account with Home read access.");
        // Before the queue folds this request into a queued or running scheduled refresh, so the forced lookup survives.
        if (request.Title != HomeModule.ScheduledTitle)
            await UserHome.Of(user).Store.RequestAreaCheckAsync(alias, ct);
        return new(alias);
    }

    public Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var readable = Readable(accounts, db);
        return jobs.Query(db).AnyAsync(job => job.Id == originalJobId &&
            readable.Any(account => account.Alias == job.ConnectionAlias), ct);
    }

    private static IQueryable<ConnectedAccountState> Readable(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(row => row.OwnerId == db.CurrentOwnerId &&
            ConnectedAccountState.HasAccess(row.AccessIds, HomeAccountAccess.ReadId));
}
