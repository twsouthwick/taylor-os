using System.Net;
using System.Text.Json;
using Polly;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class SyncCalendarJobHandler(ICalendarSyncStore store, IConnectedAccountStore accounts,
    IOutlookCalendarProvider outlook, IGoogleCalendarProvider google, CalendarAgendaCache agenda, TimeProvider clock,
    ILogger<SyncCalendarJobHandler> logger, IOwnerChangePublisher changes)
    : IJobHandler<DashboardJobPayload>
{
    internal const string GrantRefreshClientName = "TaylorOS.CalendarGrantRefresh";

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
        AddReadResilience(services.AddHttpClient<IOutlookCalendarProvider, GraphCalendarProvider>());
        AddReadResilience(services.AddHttpClient<IGoogleCalendarProvider, GoogleCalendarProvider>());
        services.AddHttpClient(GrantRefreshClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddAsKeyed();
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
        var api = "the calendar provider";
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            execution.Log.LogInformation("Checking the calendar connection and permissions.");
            var account = await accounts.GetGrantAsync(execution.OwnerId, alias, ct);
            ICalendarReader? provider = account?.Provider switch
            {
                ConnectedAccountSettings.Graph => outlook,
                ConnectedAccountSettings.Google => google,
                _ => null
            };
            if (account is null || provider is null || !account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar))
            {
                throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            }
            label = Label(account.Provider);
            (service, api) = account.Provider == ConnectedAccountSettings.Google
                ? ("Google", "Google Calendar")
                : ("Microsoft", "Microsoft Graph");
            connected = alias;
            var mailbox = new EmailMailbox(execution.OwnerId, account.ProviderAccountId);
            // Read the generation before the provider: a later reconnect or disconnect bumps it, so this write can't
            // become readable under the new connection state.
            var scope = await accounts.GetCacheScopeAsync(execution.OwnerId, alias, ct) ?? throw ConnectionChanged();
            var grant = account.Tokens;
            var grantWasRefreshed = grant.ExpiresAtUtc <= clock.GetUtcNow().AddMinutes(1);
            if (grantWasRefreshed)
            {
                grant = await RefreshGrantAsync();
            }

            // Pad the UTC window for the viewer's zone and modest staleness between refreshes.
            var utcDay = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
            var from = utcDay.AddDays(-2);
            var until = utcDay.AddDays(9);
            OutlookCalendar[] calendars;
            execution.Log.LogInformation("Reading calendars and events from {Api}.", api);
            try
            {
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && !grantWasRefreshed)
            {
                execution.Log.LogWarning("{Api} rejected calendar access. Refreshing the grant before trying again.", api);
                grant = await RefreshGrantAsync();
                execution.Log.LogInformation("Trying the calendar request again.");
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }

            execution.Log.LogInformation("Saving the refreshed agenda.");
            EnsureSaved(await store.MarkSyncedAsync(execution.Lease, account, ct), ct);
            await agenda.SaveAsync(scope, new CalendarSnapshot(from, until, calendars), ct);
            changes.Publish(execution.OwnerId, ChangeTopic.Calendar(account.ConnectionId));
            return new(new([], [], 1, 0), $"{label} calendars refreshed.");

            async Task<DelegatedTokens> RefreshGrantAsync()
            {
                execution.Log.LogInformation("Renewing {Provider} access.", label);
                DelegatedTokens refreshed;
                try
                {
                    refreshed = await provider.RefreshGrantAsync(mailbox, grant, ct);
                }
                catch (JsonException) when (account.Provider == ConnectedAccountSettings.Graph)
                {
                    throw new OutlookCalendarPayloadException("token", "$");
                }
                catch (EmailProviderException ex) when (account.Provider == ConnectedAccountSettings.Graph
                    && ex.InvalidTokenResponsePath is not null)
                {
                    throw new OutlookCalendarPayloadException("token", ex.InvalidTokenResponsePath);
                }
                EnsureSaved(await store.SaveRefreshedGrantAsync(execution.Lease, account, refreshed, ct), ct);
                return refreshed;
            }
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired)
        {
            // The provider rejected the grant (or it was revoked); the agenda cached with it must not be served again.
            if (connected is not null)
            {
                await accounts.BumpCacheGenerationAsync(execution.OwnerId, connected, CancellationToken.None);
            }
            throw new JobReconnectException("Reconnect this account in Accounts before refreshing its calendars.", "calendar_reconnect");
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.Throttled)
        {
            execution.Log.LogWarning("{Service} throttled the request (HTTP 429).", service);
            throw new TransientJobException($"{label} is throttling calendar refresh. The cached agenda was kept.", "calendar_throttled");
        }
        catch (OutlookCalendarPayloadException ex)
        {
            execution.Log.LogWarning("Microsoft returned unreadable data during {Stage} at {JsonPath}.", ex.Stage, ex.JsonPath);
            throw new JobFailedException("calendar_unreadable", "Outlook returned unreadable data. The cached agenda was kept.");
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException or JsonException or ExecutionRejectedException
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
                case EmailProviderException providerFailure:
                    execution.Log.LogWarning("The {Provider} provider failed ({Failure}).", label, providerFailure.Failure);
                    break;
            }
            throw new TransientJobException($"{label} calendars could not be refreshed. The cached agenda was kept.", "calendar_unavailable");
        }
    }

    private static string Label(string provider) => provider == ConnectedAccountSettings.Google ? "Google" : "Outlook";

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
            case CalendarWriteResult.GrantChanged:
                throw new TransientJobException("The grant was refreshed by another job. Calendar refresh will retry.",
                    "calendar_grant_changed");
            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }
    }

    private static JobFailedException ConnectionChanged() =>
        new("calendar_connection_changed", "The connection changed. Queue a new calendar refresh.");
}
