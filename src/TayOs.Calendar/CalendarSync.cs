using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polly;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class SyncCalendarJobHandler(CalendarStore store, ITayOsUser user, CalendarAgendaCache agenda, TimeProvider clock,
    ILogger<SyncCalendarJobHandler> logger, IOwnerChangePublisher changes)
    : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        CalendarConnection? connected = null;
        var label = "Calendar";
        var service = "the calendar provider";
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            execution.Log.LogInformation("Checking the calendar connection and permissions.");
            var connection = await store.ReadConnectionAsync(alias, ct);
            if (connection is null)
            {
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            }
            var (account, providerUnavailable) = await user.Accounts.ResolveAsync(alias, ct);
            // The account binds calendar reads only when its provider supports them and the grant includes calendar access.
            if (account?.IsNotAllowed<ICalendarReadFeature>() == true)
            {
                throw new JobFailedException("calendar_not_allowed", "Calendar refresh isn't allowed for this account.");
            }
            if (account?.Features.Get<ICalendarReadFeature>() is not { } calendar)
            {
                // A calendar grant whose provider is no longer configured can't refresh, so its cached agenda is dropped too.
                if (providerUnavailable)
                {
                    connected = connection;
                }
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            }
            label = account.Provider.CalendarLabel;
            service = account.Provider.Service;
            connected = connection;
            // Read the generation before the provider: a later reconnect or disconnect bumps it, so this write can't
            // become readable under the new connection state.
            var scope = CacheScope.Connection(execution.OwnerId, connection.Alias, connection.Generation);

            // Pad the UTC window for the viewer's zone and modest staleness between refreshes.
            var utcDay = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
            var from = utcDay.AddDays(-2);
            var until = utcDay.AddDays(9);
            execution.Log.LogInformation("Reading calendars and events from {Service}.", service);
            // The account renews an expiring token, and refreshes a rejected one once and reads again.
            var calendars = await calendar.ReadCalendarsAsync(from, until, ct);

            execution.Log.LogInformation("Saving the refreshed agenda.");
            EnsureSaved(await store.MarkSyncedAsync(execution.Lease, connection, ct), ct);
            await agenda.SaveAsync(scope, new CalendarSnapshot(from, until, calendars), ct);
            changes.Publish(execution.OwnerId, CalendarTopics.Calendar(connection.Alias));
            return new(new([], [], 1, 0), $"{label} calendars refreshed.");
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            // The provider rejected the grant (or it was revoked); the agenda cached with it must not be served again.
            if (connected is not null)
            {
                await store.InvalidateCacheAsync(connected, CancellationToken.None);
            }
            throw new JobReconnectException("Reconnect this account in Accounts before refreshing its calendars.", "calendar_reconnect");
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.Throttled)
        {
            execution.Log.LogWarning("{Service} throttled the request (HTTP 429).", service);
            throw new TransientJobException($"{label} is throttling calendar refresh. The cached agenda was kept.", "calendar_throttled");
        }
        catch (CalendarPayloadException ex)
        {
            execution.Log.LogWarning("{Service} returned unreadable data during {Stage} at {JsonPath}.", service, ex.Stage, ex.JsonPath);
            if (ex.Detail is not null)
            {
                execution.Log.LogWarning("Rejected continuation: {Detail}", ex.Detail);
            }
            throw new JobFailedException("calendar_unreadable", $"{label} returned unreadable data. The cached agenda was kept.");
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException or ExecutionRejectedException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Calendar refresh failed ({FailureType}).", ex.GetType().Name);
            switch (ex)
            {
                case HttpRequestException { StatusCode: { } status }:
                    execution.Log.LogWarning("{Service} returned HTTP {StatusCode}.", service, (int)status);
                    break;
                case HttpRequestException:
                    execution.Log.LogWarning("The connection to {Service} failed before an HTTP response arrived.", service);
                    break;
                case JsonException:
                    execution.Log.LogWarning("{Service} returned calendar or authorization data Taylor OS could not read.", service);
                    break;
                case TaskCanceledException:
                    execution.Log.LogWarning("The request to {Service} timed out.", service);
                    break;
                case AccountProviderException providerFailure:
                    execution.Log.LogWarning("The {Provider} provider failed ({Failure}).", label, providerFailure.Failure);
                    break;
            }
            throw new TransientJobException($"{label} calendars could not be refreshed. The cached agenda was kept.", "calendar_unavailable");
        }
    }

    private static void EnsureSaved(CalendarWriteResult result, CancellationToken ct)
    {
        switch (result)
        {
            case CalendarWriteResult.Saved:
                return;
            case CalendarWriteResult.LeaseLost:
                throw new OperationCanceledException("The calendar refresh was cancelled or its lease was lost.", ct);
            case CalendarWriteResult.ConnectionChanged:
                throw ConnectionChanged();
            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }
    }

    private static JobFailedException ConnectionChanged() =>
        new("calendar_connection_changed", "The connection changed. Queue a new calendar refresh.");
}

internal sealed class CalendarSyncAdmission(CalendarStore store) : IJobAdmissionPolicy
{
    public JobKind Kind => CalendarJobs.Sync;

    public async Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.ConnectionAlias is not { } alias || await store.ReadConnectionAsync(db, alias, ct) is null)
        {
            throw new InvalidOperationException("Select an owned account with calendar access to refresh its calendars.");
        }
        return new(alias);
    }
}

internal static class CalendarSyncRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarSync()
        {
            builder.AddJob<DashboardJobPayload, SyncCalendarJobHandler>(CalendarJobs.Sync, replaySafe: true,
                coalescing: JobCoalescing.SameKindAndConnection, connection: JobConnection.Required);
            builder.AddAccountSync<ICalendarReadFeature>(CalendarJobs.Sync, CalendarAgendaCache.RefreshInterval,
                "Today", "Scheduled calendar refresh");
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, CalendarSyncAdmission>());
            return builder;
        }
    }
}
