using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class CalendarChangeJobHandler(IJobQueue queue, ICalendarChangeSafety safety,
    IConnectedAccountStore accounts, IOutlookCalendarProvider refresh, IOutlookCalendarChanges outlook,
    ConnectedAccountSettings settings, TimeProvider clock, ILogger<CalendarChangeJobHandler> logger)
    : IJobHandler<DashboardJobPayload>
{
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Confirmed imports and clears write Outlook events. Like calendar sync, this is optional at connect: a grant without
    /// it still connects mail, and Accounts offers a reconnect to enable calendar.
    /// </summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) =>
        services.AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
            ConnectedAccountScopeUse.Optional, "Calendars.ReadWrite");

    public static void Register(IServiceCollection services)
    {
        AddConnectedAccountScopes(services);
        services.AddSingleton<ICalendarChangeSafety, CalendarChangeSafety>();
        services.AddHttpClient<IOutlookCalendarChanges, GraphCalendarChanges>(client => client.Timeout = TimeSpan.FromSeconds(25))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<CalendarChangeJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, CalendarChangeJobHandler>(
            JobKind.PreviewCalendarChanges, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, CalendarChangeJobHandler>(
            JobKind.ApplyCalendarChanges));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        try
        {
            return execution.Kind == JobKind.PreviewCalendarChanges
                ? await PreviewAsync(payload, execution, ct)
                : await ApplyAsync(payload, execution, ct);
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired)
        {
            throw Reconnect();
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Outlook calendar review failed ({FailureType}).", ex.GetType().Name);
            if (execution.Kind == JobKind.PreviewCalendarChanges)
            {
                throw new TransientJobException("Outlook could not be read. No calendar changes were made.", "calendar_unavailable");
            }
            throw new JobFailedException("calendar_unavailable", "Outlook could not be checked. No calendar changes were made. Create a fresh preview.");
        }
    }

    private async Task<JobOutcome> PreviewAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var request = payload.CalendarChange ?? throw Stale();
        if (request.Destination.Connection != execution.ConnectionAlias)
        {
            throw Stale();
        }

        var destination = await RequireScopeAsync(execution.OwnerId, request.Destination.Connection, ct);
        var source = request.Source is null ? null : request.Source.Connection == destination.Alias ? destination
            : await RequireScopeAsync(execution.OwnerId, request.Source.Connection, ct);
        var (destinationGrant, sourceGrant) = await ReadGrantsAsync(execution.OwnerId, destination, source, ct);
        var changes = await outlook.PreviewAsync(request, destinationGrant, sourceGrant, ct);
        await RequireCurrentAsync(execution.OwnerId, destination, source, ct);
        var plan = new CalendarChangePlan(execution.OwnerId, execution.Id, clock.GetUtcNow() + PreviewLifetime,
            request, destination, source, changes);
        var (_, end) = request.GetWindow();
        var names = (await accounts.ListAsync(execution.OwnerId, ct)).ToDictionary(account => account.Id, account => account.DisplayName);
        var destinationLabel = $"{names.GetValueOrDefault(destination.Alias, "Outlook")} / {changes.DestinationName}";
        var scope = source is not null
            ? $"{names.GetValueOrDefault(source.Alias, "Outlook")} / {changes.SourceName} → {destinationLabel}" : destinationLabel;
        TabSummary[] summaries = [
            new("scope", scope, "Reviewed scope",
                $"{request.From:yyyy-MM-dd} to {end:yyyy-MM-dd} UTC (end excluded).", "Calendar"),
            .. changes.Notes.Select((note, index) => new TabSummary($"note-{index}", "Review note", note, Source: "Calendar")),
            .. changes.Actions.Select(action => new TabSummary(action.Key, action.Title, action.Label, action.Details, "Calendar"))
        ];
        return new(new JobResult(summaries, [], 0, 0) { CalendarPlan = plan },
            changes.Actions.Length == 0 ? "No calendar changes to apply." : "Review the exact Outlook changes before applying.");
    }

    private async Task<JobOutcome> ApplyAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        if (payload.CalendarPreviewId is not { } previewId || execution.Checkpoint != 0
            || await queue.GetAsync(execution.OwnerId, previewId, ct) is not
                { Kind: JobKind.PreviewCalendarChanges, Status: WorkItemStatus.Completed } preview
            || queue.ReadResult(preview)?.CalendarPlan is not { } plan || plan.Owner != execution.OwnerId
            || plan.PreviewId != previewId || plan.Destination.Alias != execution.ConnectionAlias
            || plan.Request.Destination.Connection != plan.Destination.Alias || plan.Request.Source?.Connection != plan.Source?.Alias
            || plan.Changes.Actions.Length == 0 || plan.Expires <= clock.GetUtcNow())
        {
            throw Stale();
        }
        await RequireCurrentAsync(plan.Owner, plan.Destination, plan.Source, ct);
        var (destinationGrant, sourceGrant) = await ReadGrantsAsync(plan.Owner, plan.Destination, plan.Source, ct);
        var current = await outlook.PreviewAsync(plan.Request, destinationGrant, sourceGrant, ct);
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(plan.Changes), JsonSerializer.SerializeToElement(current)))
        {
            throw Stale();
        }

        var result = plan.InitialApplyResult();
        var summaries = result.Summaries.ToArray();
        var created = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var action in plan.Changes.Actions)
        {
            ct.ThrowIfCancellationRequested();
            var progress = index * 99 / summaries.Length;
            var armed = false;
            try
            {
                var id = await outlook.ApplyAsync(plan.Request.Destination, destinationGrant, action, created, BeforeWriteAsync, ct);
                if (!armed)
                {
                    throw new InvalidOperationException("Outlook did not run the write guard.");
                }
                if (id is not null)
                {
                    created.Add(action.Key, id);
                }
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested && !armed
                || ex.CancellationToken == ct && (!armed || ct.IsCancellationRequested))
            {
                if (armed)
                {
                    await SaveReceiptAsync("Untouched", "Cancelled before the Outlook request was sent.");
                }
                throw;
            }
            catch (Exception ex) when (ex is JobFailureException or EmailProviderException or HttpRequestException
                or JsonException or InvalidOperationException or OperationCanceledException)
            {
                logger.LogWarning("Outlook calendar apply stopped ({FailureType}).", ex.GetType().Name);
                var ambiguous = armed && ex is not (JobFailedException or JobReconnectException or EmailProviderException)
                    && (ex is not HttpRequestException http || http.StatusCode is null || (int)http.StatusCode >= 500);
                result = result with { FailedSteps = 1 };
                var message = ambiguous
                    ? "Outlook did not confirm the outcome. Reconcile it with a fresh preview; do not replay."
                    : ex is JobFailureException { UserMessage: { } reason } ? reason
                    : ex is CalendarChangeRejectedException changeRejected ? changeRejected.Message
                    : "Outlook stopped accepting changes. Create a fresh preview before applying more changes.";
                await SaveReceiptAsync(ambiguous ? "Outcome unconfirmed" : "Failed", message);
                return new(result, message);
            }

            result = result with { SuccessfulSteps = result.SuccessfulSteps + 1 };
            await SaveReceiptAsync("Applied", "Outlook confirmed the change.");
            index++;

            async Task<IAsyncDisposable> BeforeWriteAsync(CancellationToken token)
            {
                var guard = await safety.GuardWriteAsync(execution.Lease, plan, token);
                try
                {
                    summaries[index] = summaries[index] with { Value = "Outcome unconfirmed" };
                    await execution.ReportAsync(execution.Checkpoint + 1, progress,
                        "Sending a reviewed change to Outlook.", result with { Summaries = summaries }, token);
                    armed = true;
                    return guard;
                }
                catch
                {
                    await guard.DisposeAsync();
                    throw;
                }
            }

            async Task SaveReceiptAsync(string state, string message)
            {
                summaries[index] = summaries[index] with { Value = state };
                result = result with { Summaries = summaries };
                await execution.ReportProviderReceiptAsync(execution.Checkpoint + 1,
                    (index + 1) * 99 / summaries.Length, message, result);
            }
        }
        return new(result, "Outlook calendar changes applied.");
    }

    private async Task<(MailboxGrant Destination, MailboxGrant? Source)> ReadGrantsAsync(Guid owner,
        CalendarConnection destination, CalendarConnection? source, CancellationToken ct)
    {
        var destinationGrant = await ReadGrantAsync(owner, destination, ct);
        return (destinationGrant, source is null ? null : source == destination ? destinationGrant : await ReadGrantAsync(owner, source, ct));
    }

    private async Task<MailboxGrant> ReadGrantAsync(Guid owner, CalendarConnection scope, CancellationToken ct)
    {
        var grant = await accounts.GetGrantAsync(owner, scope.Alias, ct);
        if (grant is null || grant.Revision != scope.Revision)
        {
            throw Stale();
        }
        if (grant.Provider != ConnectedAccountProviders.Graph || !grant.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar)
            || settings.Find(ConnectedAccountSettings.Graph)?.ClientId != grant.Tokens.ClientId)
        {
            throw Reconnect();
        }
        if (grant.Tokens.ExpiresAtUtc <= clock.GetUtcNow().AddMinutes(1))
        {
            var tokens = await refresh.RefreshGrantAsync(new(owner, grant.ProviderAccountId), grant.Tokens, ct);
            grant = await accounts.SaveRefreshedTokensAsync(owner, grant, tokens, ct) ?? throw Stale();
        }
        return grant;
    }

    private async Task<CalendarConnection> RequireScopeAsync(Guid owner, string alias, CancellationToken ct) =>
        await safety.ReadAsync(owner, alias, ct) ?? throw Stale();

    private async Task RequireCurrentAsync(Guid owner, CalendarConnection destination, CalendarConnection? source, CancellationToken ct)
    {
        if (destination != await RequireScopeAsync(owner, destination.Alias, ct)
            || source is not null && source != await RequireScopeAsync(owner, source.Alias, ct))
        {
            throw Stale();
        }
    }

    private static JobFailedException Stale() =>
        new("calendar_preview_stale", "The Outlook connections, calendars or events changed, or the preview expired. Create a fresh preview.");

    private static JobReconnectException Reconnect() =>
        new("Reconnect Outlook in Accounts, allow calendar write access, then create a fresh preview.", "calendar_reconnect");
}
