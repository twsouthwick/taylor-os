using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class SyncCalendarJobHandler(ICalendarSyncStore store, IConnectedAccountStore accounts,
    IOutlookCalendarProvider provider, CalendarAgendaCache agenda, TimeProvider clock, ILogger<SyncCalendarJobHandler> logger)
    : IJobHandler<DashboardJobPayload>
{
    /// <summary>Calendar sync reads calendars. It is optional at connect: a grant without it still connects mail.</summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) =>
        services.AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
            ConnectedAccountScopeUse.Optional, "Calendars.Read");

    public static void Register(IServiceCollection services)
    {
        AddConnectedAccountScopes(services);
        services.AddSingleton<CalendarStore>();
        services.AddSingleton<ICalendarSyncStore>(services => services.GetRequiredService<CalendarStore>());
        services.AddSingleton<CalendarAgendaCache>();
        services.AddHttpClient<IOutlookCalendarProvider, GraphCalendarProvider>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<SyncCalendarJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncCalendarJobHandler>(JobKind.SyncCalendar, replaySafe: true));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        string? connected = null;
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            execution.Log.LogInformation("Checking the Outlook connection and calendar permissions.");
            var account = await accounts.GetGrantAsync(execution.OwnerId, alias, ct);
            if (account?.Provider != ConnectedAccountSettings.Graph
                || !account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar))
            {
                throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            }
            connected = alias;
            var mailbox = new EmailMailbox(execution.OwnerId, account.ProviderAccountId);
            // Read the generation before Outlook: a later reconnect or disconnect bumps it, so this write can't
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
            execution.Log.LogInformation("Reading calendars and events from Microsoft Graph.");
            try
            {
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && !grantWasRefreshed)
            {
                execution.Log.LogWarning("Microsoft Graph rejected calendar access. Refreshing the grant before trying again.");
                grant = await RefreshGrantAsync();
                execution.Log.LogInformation("Trying the calendar request again.");
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }

            execution.Log.LogInformation("Saving the refreshed agenda.");
            EnsureSaved(await store.MarkSyncedAsync(execution.Lease, account, ct), ct);
            await agenda.SaveAsync(scope, new CalendarSnapshot(from, until, calendars), ct);
            return new(new([], [], 1, 0), "Outlook calendars refreshed.");

            async Task<DelegatedTokens> RefreshGrantAsync()
            {
                execution.Log.LogInformation("Renewing Outlook access.");
                var refreshed = await provider.RefreshGrantAsync(mailbox, grant, ct);
                EnsureSaved(await store.SaveRefreshedGrantAsync(execution.Lease, account, refreshed, ct), ct);
                return refreshed;
            }
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired)
        {
            // Outlook rejected the grant (or it was revoked); the agenda cached with it must not be served again.
            if (connected is not null)
            {
                await accounts.BumpCacheGenerationAsync(execution.OwnerId, connected, CancellationToken.None);
            }
            throw new JobReconnectException("Reconnect Outlook before refreshing calendars.", "calendar_reconnect");
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.Throttled)
        {
            execution.Log.LogWarning("Microsoft throttled the request (HTTP 429).");
            throw new TransientJobException("Outlook is throttling calendar refresh. The cached agenda was kept.", "calendar_throttled");
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException or JsonException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Outlook calendar refresh failed ({FailureType}).", ex.GetType().Name);
            switch (ex)
            {
                case HttpRequestException { StatusCode: { } status }:
                    execution.Log.LogWarning("Microsoft returned HTTP {StatusCode}.", (int)status);
                    break;
                case HttpRequestException:
                    execution.Log.LogWarning("The connection to Microsoft failed before an HTTP response arrived.");
                    break;
                case JsonException:
                    execution.Log.LogWarning("Microsoft returned calendar or authorization data Taylor OS could not read.");
                    break;
                case TaskCanceledException:
                    execution.Log.LogWarning("The request to Microsoft timed out.");
                    break;
                case EmailProviderException providerFailure:
                    execution.Log.LogWarning("The Outlook provider failed ({Failure}).", providerFailure.Failure);
                    break;
            }
            throw new TransientJobException("Outlook calendars could not be refreshed. The cached agenda was kept.", "calendar_unavailable");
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
            case CalendarWriteResult.GrantChanged:
                throw new TransientJobException("The Outlook grant was refreshed by another job. Calendar refresh will retry.",
                    "calendar_grant_changed");
            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }
    }

    private static JobFailedException ConnectionChanged() =>
        new("calendar_connection_changed", "The Outlook connection changed. Queue a new calendar refresh.");
}
