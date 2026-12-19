using System.Net;
using System.Text.Json;
using Polly;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class SyncCalendarJobHandler(ICalendarSyncStore store, IConnectedAccountStore accounts,
    IConnectedAccountBinder binder, CalendarAgendaCache agenda, TimeProvider clock,
    ILogger<SyncCalendarJobHandler> logger, IOwnerChangePublisher changes)
    : IJobHandler<DashboardJobPayload>
{
    /// <summary>Calendar sync reads calendars. It is optional at connect: a grant without it still connects mail.</summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) => services
        .AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
            ConnectedAccountScopeUse.Optional, "Calendars.Read")
        .AddConnectedAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Calendar,
            ConnectedAccountScopeUse.Optional, GoogleCalendarProvider.ReadScope);

    public static void Register(IServiceCollection services)
    {
        AddConnectedAccountScopes(services);
        services.AddSingleton<CalendarStore>();
        services.AddSingleton<ICalendarSyncStore>(services => services.GetRequiredService<CalendarStore>());
        services.AddSingleton<CalendarAgendaCache>();
        AddReadResilience(services.AddHttpClient<GraphCalendarProvider>());
        AddReadResilience(services.AddHttpClient<GoogleCalendarProvider>());
        services.AddScoped<SyncCalendarJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncCalendarJobHandler>(JobKind.SyncCalendar, replaySafe: true));
    }

    private static void AddReadResilience(IHttpClientBuilder client)
    {
        // Token exchanges use a different transport. Let the job handle provider throttling, as before.
        client.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddStandardResilienceHandler(options =>
            {
                var retryTransient = options.Retry.ShouldHandle;
                options.Retry.ShouldHandle = args =>
                    args.Context.GetRequestMessage()?.Method is { } method && (method == HttpMethod.Get || method == HttpMethod.Head)
                        && args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests
                        ? retryTransient(args)
                        : ValueTask.FromResult(false);
                options.Retry.MaxRetryAttempts = 1;

                var breakOnTransient = options.CircuitBreaker.ShouldHandle;
                options.CircuitBreaker.ShouldHandle = args => args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests
                    ? ValueTask.FromResult(false)
                    : breakOnTransient(args);
            });
        // The standard handler disables HttpClient's timeout, but its own budget stops at response headers.
        client.ConfigureHttpClient(http => http.Timeout = TimeSpan.FromSeconds(30));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        string? connected = null;
        var label = "Calendar";
        var service = "the calendar provider";
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            execution.Log.LogInformation("Checking the calendar connection and permissions.");
            var grant = await accounts.GetGrantAsync(execution.OwnerId, alias, ct);
            var account = grant is null ? null : binder.Bind(execution.OwnerId, grant);
            // The account binds calendar reads only when its provider supports them and the grant includes calendar access.
            if (grant is null || account?.Get<ICalendarReadFeature>() is not { } calendar)
            {
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            }
            label = account.Provider.CalendarLabel;
            service = account.Provider.Service;
            connected = alias;
            // Read the generation before the provider: a later reconnect or disconnect bumps it, so this write can't
            // become readable under the new connection state.
            var scope = await accounts.GetCacheScopeAsync(execution.OwnerId, alias, ct) ?? throw ConnectionChanged();

            // Pad the UTC window for the viewer's zone and modest staleness between refreshes.
            var utcDay = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
            var from = utcDay.AddDays(-2);
            var until = utcDay.AddDays(9);
            execution.Log.LogInformation("Reading calendars and events from {Service}.", service);
            // The account renews an expiring token, and refreshes a rejected one once and reads again.
            var calendars = await calendar.ReadCalendarsAsync(from, until, ct);

            execution.Log.LogInformation("Saving the refreshed agenda.");
            EnsureSaved(await store.MarkSyncedAsync(execution.Lease, grant, ct), ct);
            await agenda.SaveAsync(scope, new CalendarSnapshot(from, until, calendars), ct);
            changes.Publish(execution.OwnerId, ChangeTopic.Calendar(grant.ConnectionId));
            return new(new([], [], 1, 0), $"{label} calendars refreshed.");
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            // The provider rejected the grant (or it was revoked); the agenda cached with it must not be served again.
            if (connected is not null)
            {
                await accounts.BumpCacheGenerationAsync(execution.OwnerId, connected, CancellationToken.None);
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
