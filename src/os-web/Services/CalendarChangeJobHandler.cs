using System.Text.Json;
using TayOs.Models;
using TayOs.Providers.Microsoft;

namespace TayOs.Services;

internal sealed class CalendarChangeJobHandler(IJobQueue queue, ICalendarChangeSafety safety,
    IConnectedAccountStore accounts, IConnectedAccountBinder binder, TimeProvider clock, ILogger<CalendarChangeJobHandler> logger)
    : IJobHandler<DashboardJobPayload>
{
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    // The destination's calendar name, such as "Outlook", once its account is bound.
    private string _label = "The calendar provider";

    /// <summary>
    /// Confirmed imports and clears write calendar events, which only Outlook supports. Like calendar sync, this is optional
    /// at connect: a grant without it still connects mail, and Accounts offers a reconnect to enable calendar.
    /// </summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) =>
        services.AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
            ConnectedAccountScopeUse.Optional, typeof(ICalendarWriteFeature), GraphAccountProvider.CalendarWriteScope);

    public static void Register(IServiceCollection services)
    {
        AddConnectedAccountScopes(services);
        services.AddScoped<ICalendarChangeSafety, CalendarChangeSafety>();
        services.AddScoped<CalendarChangeJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, CalendarChangeJobHandler>(
            JobKind.PreviewCalendarChanges, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, CalendarChangeJobHandler>(
            JobKind.ApplyCalendarChanges));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        _label = "The calendar provider";
        try
        {
            return execution.Kind == JobKind.PreviewCalendarChanges
                ? await PreviewAsync(payload, execution, ct)
                : await ApplyAsync(payload, execution, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            throw Reconnect();
        }
        catch (FeatureUnavailableException ex) when (ex.Feature == typeof(ICalendarWriteFeature))
        {
            // BindAsync reports an unsupported provider itself, so only a grant that doesn't allow changes reaches here.
            throw Reconnect();
        }
        catch (CalendarChangeFailureException ex)
        {
            throw ToJobFailure(ex);
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Calendar change review failed ({FailureType}).", ex.GetType().Name);
            if (execution.Kind == JobKind.PreviewCalendarChanges)
            {
                throw new TransientJobException($"{_label} could not be read. No calendar changes were made.", "calendar_unavailable");
            }
            throw new JobFailedException("calendar_unavailable",
                $"{_label} could not be checked. No calendar changes were made. Create a fresh preview.");
        }
    }

    private async Task<JobOutcome> PreviewAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        var request = payload.CalendarChange ?? throw Stale();
        if (request.Destination.Connection != execution.ConnectionAlias)
        {
            throw Stale();
        }

        var destination = await RequireScopeAsync(request.Destination.Connection, ct);
        var source = request.Source is null ? null : request.Source.Connection == destination.Alias ? destination
            : await RequireScopeAsync(request.Source.Connection, ct);
        var (destinationCalendar, sourceCalendar) = await BindAsync(destination, source, ct);
        var changes = await destinationCalendar.PreviewAsync(request, sourceCalendar, ct);
        await RequireCurrentAsync(destination, source, ct);
        var plan = new CalendarChangePlan(execution.OwnerId, execution.Id, clock.GetUtcNow() + PreviewLifetime,
            request, destination, source, changes);
        var (_, end) = request.GetWindow();
        var names = (await accounts.ListAsync(ct)).ToDictionary(account => account.Id, account => account.DisplayName);
        var destinationLabel = $"{names.GetValueOrDefault(destination.Alias, _label)} / {changes.DestinationName}";
        var scope = source is not null
            ? $"{names.GetValueOrDefault(source.Alias, _label)} / {changes.SourceName} → {destinationLabel}" : destinationLabel;
        TabSummary[] summaries = [
            new("scope", scope, "Reviewed scope",
                $"{request.From:yyyy-MM-dd} to {end:yyyy-MM-dd} UTC (end excluded).", "Calendar"),
            .. changes.Notes.Select((note, index) => new TabSummary($"note-{index}", "Review note", note, Source: "Calendar")),
            .. changes.Actions.Select(action => new TabSummary(action.Key, action.Title, action.Label, action.Details, "Calendar"))
        ];
        return new(new JobResult(summaries, [], 0, 0) { CalendarPlan = plan },
            changes.Actions.Length == 0 ? "No calendar changes to apply." : $"Review the exact {_label} changes before applying.");
    }

    private async Task<JobOutcome> ApplyAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        if (payload.CalendarPreviewId is not { } previewId || execution.Checkpoint != 0
            || await queue.GetAsync(previewId, ct) is not
                { Kind: JobKind.PreviewCalendarChanges, Status: WorkItemStatus.Completed } preview
            || queue.ReadResult(preview)?.CalendarPlan is not { } plan || plan.Owner != execution.OwnerId
            || plan.PreviewId != previewId || plan.Destination.Alias != execution.ConnectionAlias
            || plan.Request.Destination.Connection != plan.Destination.Alias || plan.Request.Source?.Connection != plan.Source?.Alias
            || plan.Changes.Actions.Length == 0 || plan.Expires <= clock.GetUtcNow())
        {
            throw Stale();
        }
        await RequireCurrentAsync(plan.Destination, plan.Source, ct);
        var (destinationCalendar, sourceCalendar) = await BindAsync(plan.Destination, plan.Source, ct);
        var current = await destinationCalendar.PreviewAsync(plan.Request, sourceCalendar, ct);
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
                var id = await destinationCalendar.ApplyAsync(plan.Request.Destination, action, created, BeforeWriteAsync, ct);
                if (!armed)
                {
                    throw new InvalidOperationException("The calendar write did not run its guard.");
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
                    await SaveReceiptAsync("Untouched", $"Cancelled before the {_label} request was sent.");
                }
                throw;
            }
            catch (Exception ex) when (ex is JobFailureException or CalendarChangeFailureException or AccountProviderException
                or HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                var failure = ex is CalendarChangeFailureException calendar ? ToJobFailure(calendar) : ex;
                logger.LogWarning("Calendar change apply stopped ({FailureType}).", failure.GetType().Name);
                var ambiguous = armed && failure is not (JobFailedException or JobReconnectException or AccountProviderException)
                    && (failure is not HttpRequestException http || http.StatusCode is null || (int)http.StatusCode >= 500);
                result = result with { FailedSteps = 1 };
                var message = ambiguous
                    ? $"{_label} did not confirm the outcome. Reconcile it with a fresh preview; do not replay."
                    : failure is JobFailureException { UserMessage: { } reason } ? reason
                    : failure is CalendarChangeRejectedException changeRejected ? changeRejected.Message
                    : $"{_label} stopped accepting changes. Create a fresh preview before applying more changes.";
                await SaveReceiptAsync(ambiguous ? "Outcome unconfirmed" : "Failed", message);
                return new(result, message);
            }

            result = result with { SuccessfulSteps = result.SuccessfulSteps + 1 };
            await SaveReceiptAsync("Applied", $"{_label} confirmed the change.");
            index++;

            async Task<IAsyncDisposable> BeforeWriteAsync(CancellationToken token)
            {
                var guard = await safety.GuardWriteAsync(execution.Lease, plan, token);
                try
                {
                    summaries[index] = summaries[index] with { Value = "Outcome unconfirmed" };
                    await execution.ReportAsync(execution.Checkpoint + 1, progress,
                        $"Sending a reviewed change to {_label}.", result with { Summaries = summaries }, token);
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
                await execution.ReportCalendarReceiptAsync(execution.Checkpoint + 1,
                    (index + 1) * 99 / summaries.Length, message, result);
            }
        }
        return new(result, $"{_label} calendar changes applied.");
    }

    private static JobFailureException ToJobFailure(CalendarChangeFailureException failure) => failure.Kind switch
    {
        CalendarChangeFailureKind.ReconnectRequired => new JobReconnectException(failure.Message, failure.ErrorCode),
        CalendarChangeFailureKind.OutcomeUnconfirmed => new TransientJobException(failure.Message, failure.ErrorCode),
        _ => new JobFailedException(failure.ErrorCode, failure.Message)
    };

    private async Task<(ICalendarWriteFeature Destination, ICalendarWriteFeature? Source)> BindAsync(
        CalendarConnection destination, CalendarConnection? source, CancellationToken ct)
    {
        var destinationCalendar = await BindAsync(destination, ct, destination: true);
        return (destinationCalendar,
            source is null ? null : source == destination ? destinationCalendar : await BindAsync(source, ct));
    }

    private async Task<ICalendarWriteFeature> BindAsync(CalendarConnection scope, CancellationToken ct,
        bool destination = false)
    {
        var grant = await accounts.GetGrantAsync(scope.Alias, ct);
        if (grant is null || grant.Revision != scope.Revision)
        {
            throw Stale();
        }
        // The account has calendar changes only where its provider supports them and the grant includes calendar access.
        var account = binder.Bind(grant) ?? throw Reconnect();
        if (destination)
        {
            _label = account.Provider.CalendarLabel;
        }
        try
        {
            return account.Require<ICalendarWriteFeature>();
        }
        catch (FeatureUnavailableException ex) when (ex.Reason == FeatureUnavailableReason.NotSupported)
        {
            throw new JobFailedException("calendar_changes_not_supported",
                $"{account.Provider.CalendarLabel} calendars can't be changed here. No calendar changes were made.");
        }
    }

    private async Task<CalendarConnection> RequireScopeAsync(string alias, CancellationToken ct) =>
        await safety.ReadAsync(alias, ct) ?? throw Stale();

    private async Task RequireCurrentAsync(CalendarConnection destination, CalendarConnection? source, CancellationToken ct)
    {
        if (destination != await RequireScopeAsync(destination.Alias, ct)
            || source is not null && source != await RequireScopeAsync(source.Alias, ct))
        {
            throw Stale();
        }
    }

    private static JobFailedException Stale() =>
        new("calendar_preview_stale",
            "The calendar connections, calendars or events changed, or the preview expired. Create a fresh preview.");

    private static JobReconnectException Reconnect() =>
        new("Reconnect the account in Accounts, allow calendar write access, then create a fresh preview.", "calendar_reconnect");
}
