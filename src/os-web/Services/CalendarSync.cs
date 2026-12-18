using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class SyncCalendarJobHandler(ICalendarSyncStore store, IConnectedAccountStore accounts,
    IOutlookCalendarProvider provider, TimeProvider clock, ILogger<SyncCalendarJobHandler> logger)
    : IJobHandler<DashboardJobPayload>
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<CalendarStore>();
        services.AddSingleton<ICalendarSyncStore>(services => services.GetRequiredService<CalendarStore>());
        services.AddHttpClient<IOutlookCalendarProvider, GraphCalendarProvider>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<SyncCalendarJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncCalendarJobHandler>(JobKind.SyncCalendar, replaySafe: true));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            var account = await accounts.GetGrantAsync(execution.OwnerId, alias, ct);
            if (account?.Provider != ConnectedAccountSettings.Graph)
            {
                throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            }
            var mailbox = new EmailMailbox(execution.OwnerId, account.ProviderAccountId);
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
            try
            {
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && !grantWasRefreshed)
            {
                grant = await RefreshGrantAsync();
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }

            var snapshot = new CalendarSnapshot(from, until, calendars);
            EnsureSaved(await store.SaveSnapshotAsync(execution.Lease, account, snapshot, ct), ct);
            return new(new([], [], 1, 0), "Outlook calendars refreshed.");

            async Task<DelegatedTokens> RefreshGrantAsync()
            {
                var refreshed = await provider.RefreshGrantAsync(mailbox, grant, ct);
                EnsureSaved(await store.SaveRefreshedGrantAsync(execution.Lease, account, refreshed, ct), ct);
                return refreshed;
            }
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired)
        {
            throw new JobReconnectException("Reconnect Outlook before refreshing calendars.", "calendar_reconnect");
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.Throttled)
        {
            throw new TransientJobException("Outlook is throttling calendar refresh. Saved events were kept.", "calendar_throttled");
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException or JsonException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Outlook calendar refresh failed ({FailureType}).", ex.GetType().Name);
            throw new TransientJobException("Outlook calendars could not be refreshed. Saved events were kept.", "calendar_unavailable");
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
