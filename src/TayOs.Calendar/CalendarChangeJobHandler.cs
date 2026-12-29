using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using static TayOs.Calendar.CalendarChangeSafety;

namespace TayOs.Calendar;

internal sealed class CalendarChangeJobHandler(TimeProvider clock,
    ILogger<CalendarChangeJobHandler> logger, IConnectedAccountRevisions revisions)
    : IJobHandler<JobPayload<CalendarChangeRequest>>, IJobHandler<JobPayload<Guid>>
{
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    // The destination's calendar name, such as "Outlook", once its account is bound.
    private string _label = "The calendar provider";

    public Task<JobOutcome> RunAsync(JobPayload<CalendarChangeRequest> payload, JobContext context, CancellationToken ct) =>
        RunAsync(() => PreviewAsync(payload.Input, context, ct), preview: true, ct);

    public Task<JobOutcome> RunAsync(JobPayload<Guid> payload, JobContext context, CancellationToken ct) =>
        RunAsync(() => ApplyAsync(payload.Input, context, ct), preview: false, ct);

    private async Task<JobOutcome> RunAsync(Func<Task<JobOutcome>> run, bool preview, CancellationToken ct)
    {
        _label = "The calendar provider";
        try
        {
            return await run();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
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
            if (preview)
            {
                throw new TransientJobException($"{_label} could not be read. No calendar changes were made.", "calendar_unavailable");
            }
            throw new JobFailedException("calendar_unavailable",
                $"{_label} could not be checked. No calendar changes were made. Create a fresh preview.");
        }
    }

    private async Task<JobOutcome> PreviewAsync(CalendarChangeRequest request, JobContext context, CancellationToken ct)
    {
        if (request.Destination.Connection != context.Job.ConnectionAlias)
        {
            throw Stale();
        }

        var (_, _, plans, safety) = UserCalendarStores.Of(context.User);
        var destination = await safety.RequireConnectionAsync(request.Destination.Connection, ct);
        var source = request.Source is null ? null : request.Source.Connection == destination.Alias ? destination
            : await safety.RequireConnectionAsync(request.Source.Connection, ct);
        var (destinationCalendar, sourceCalendar) = await BindAsync(context.User, safety, destination, source, ct);
        var changes = await destinationCalendar.PreviewAsync(request, sourceCalendar, ct);
        var plan = new CalendarChangePlan(context.User.Id, context.Job.Id, clock.GetUtcNow() + PreviewLifetime,
            request, destination, source, changes);
        await plans.SaveAsync(plan, context.Job.Lease, ct);
        var (_, end) = request.GetWindow();
        var names = (await context.User.ReadAccountsAsync(ct)).ToDictionary(account => account.Alias, account => account.DisplayName);
        var destinationLabel = $"{names.GetValueOrDefault(destination.Alias, _label)} / {changes.DestinationName}";
        var scope = source is not null
            ? $"{names.GetValueOrDefault(source.Alias, _label)} / {changes.SourceName} → {destinationLabel}" : destinationLabel;
        TabSummary[] summaries = [
            new("scope", scope, "Reviewed scope",
                $"{request.From:yyyy-MM-dd} to {end:yyyy-MM-dd} UTC (end excluded).", "Calendar"),
            .. changes.Notes.Select((note, index) => new TabSummary($"note-{index}", "Review note", note, Source: "Calendar")),
            .. changes.Actions.Select(action => new TabSummary(action.Key, action.Title, action.Label, action.Details, "Calendar"))
        ];
        var result = new JobResult(summaries, [], 0, 0);
        return new(changes.Actions.Length == 0 ? result : result.WithSection(CalendarJobs.PreviewExpiresSection, new CalendarPreviewInfo(plan.Expires)),
            changes.Actions.Length == 0 ? "No calendar changes to apply." : $"Review the exact {_label} changes before applying.");
    }

    private async Task<JobOutcome> ApplyAsync(Guid previewId, JobContext context, CancellationToken ct)
    {
        var (_, _, plans, safety) = UserCalendarStores.Of(context.User);
        if (context.Checkpoint != 0
            || await plans.ReadCompletedAsync(previewId, ct) is not { } plan || plan.Owner != context.User.Id
            || plan.Destination.Alias != context.Job.ConnectionAlias || plan.Expires <= clock.GetUtcNow())
        {
            throw Stale();
        }
        await RequireCurrentAsync(safety, plan.Destination, plan.Source, ct);
        var (destinationCalendar, sourceCalendar) = await BindAsync(context.User, safety, plan.Destination, plan.Source, ct);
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
                if (armed)
                {
                    throw new InvalidOperationException("A reviewed calendar change can only be sent once.");
                }
                var guard = await safety.GuardWriteAsync(context.Job.Lease, plan, token);
                try
                {
                    summaries[index] = summaries[index] with { Value = "Outcome unconfirmed" };
                    await context.ReportAsync(context.Checkpoint + 1, progress,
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
                // The receipt is saved even after cancellation, so only the worker's own attempt can record it.
                await context.ReportWriteReceiptAsync(context.Checkpoint + 1,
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
        ITayOsUser user, CalendarChangeSafety safety, CalendarConnection destination, CalendarConnection? source, CancellationToken ct)
    {
        var destinationCalendar = await BindAsync(user, safety, destination, ct, destination: true);
        return (destinationCalendar,
            source is null ? null : source == destination ? destinationCalendar : await BindAsync(user, safety, source, ct));
    }

    private async Task<ICalendarWriteFeature> BindAsync(ITayOsUser user, CalendarChangeSafety safety, CalendarConnection scope, CancellationToken ct,
        bool destination = false)
    {
        // The account has calendar changes only where its provider supports them and the grant includes calendar access.
        var (account, _) = await revisions.BindAsync(user, scope.Alias, scope.Revision, ct);
        if (scope != await safety.RequireConnectionAsync(scope.Alias, ct))
        {
            throw Stale();
        }
        if (account is null)
        {
            throw Reconnect();
        }
        if (destination)
        {
            _label = account.Provider.CalendarLabel;
        }
        if (account.Features.Get<ICalendarWriteFeature>() is { } writes)
        {
            return writes;
        }
        if (account.IsNotAllowed<ICalendarWriteFeature>())
        {
            throw new JobFailedException("calendar_changes_not_allowed",
                "Calendar changes aren't allowed for this account. No calendar changes were made.");
        }
        if (account.Features.Get<AccountFeatureGrantRequirements>()?.Features.Contains(typeof(ICalendarWriteFeature)) == true)
        {
            throw new JobReconnectException("Add change calendar access for this account in Accounts. No calendar changes were made.",
                "calendar_write_access_required");
        }
        throw new JobFailedException("calendar_changes_not_supported",
            $"{account.Provider.CalendarLabel} calendars can't be changed here. No calendar changes were made.");
    }

    private static async Task RequireCurrentAsync(CalendarChangeSafety safety, CalendarConnection destination,
        CalendarConnection? source, CancellationToken ct)
    {
        if (destination != await safety.RequireConnectionAsync(destination.Alias, ct)
            || source is not null && source != await safety.RequireConnectionAsync(source.Alias, ct))
        {
            throw Stale();
        }
    }

    private static JobReconnectException Reconnect() =>
        new("Reconnect the account in Accounts, allow calendar write access, then create a fresh preview.", "calendar_reconnect");
}

internal sealed class CalendarPreviewAdmission(IConnectedAccountState accounts) : IJobAdmissionPolicy
{
    public JobKind Kind => CalendarJobKinds.PreviewCalendarChanges;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        var change = RequireChange(request);
        change.Validate();
        if (request.ConnectionAlias != change.Destination.Connection
            || await CalendarStore.ReadConnectionAsync(accounts, db, change.Destination.Connection, ct) is null
            || change.Source is { } source && await CalendarStore.ReadConnectionAsync(accounts, db, source.Connection, ct) is null)
        {
            throw new CalendarChangeRejectedException("Select calendars from your own connections.");
        }
        return new(request.ConnectionAlias);
    }

    public void ValidateExisting(TabWorkRequest request, string payload)
    {
        if (CalendarChangeJobRegistration.ReadPreview(payload).Input != RequireChange(request))
        {
            throw new CalendarChangeRejectedException("The request ID already belongs to a different calendar selection.");
        }
    }

    internal static CalendarChangeRequest RequireChange(TabWorkRequest request) =>
        request.Input as CalendarChangeRequest ?? throw new CalendarChangeRejectedException("Select calendars and a UTC date range.");
}

internal sealed class CalendarApplyAdmission(IConnectedAccountState accounts, IJobStateStore jobs,
    IDataProtectionProvider protection, ILogger<CalendarChangePlans> logger) : IJobAdmissionPolicy
{
    public JobKind Kind => CalendarJobKinds.ApplyCalendarChanges;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.Input is not null || request.PreviewJobId is not { } id
            || await CalendarChangePlans.ReadCompletedAsync(db, id, jobs, protection, logger, ct) is not { } plan
            || request.ConnectionAlias is { } alias && alias != plan.Destination.Alias
            || plan.Expires <= await jobs.DatabaseTimeAsync(db, ct) || !await CalendarStore.IsCurrentAsync(accounts, db, plan, ct))
        {
            throw new CalendarChangeRejectedException(
                "Confirm a current calendar preview. Create a fresh preview if it expired or the connection changed.");
        }
        return new(plan.Destination.Alias, plan.InitialApplyResult());
    }

    public void ValidateExisting(TabWorkRequest request, string payload) =>
        throw new CalendarChangeRejectedException("That calendar preview was already used. Create a fresh preview.");
}

internal sealed class CalendarWriteReceipts : IJobWriteReceiptPolicy
{
    public JobKind Kind => CalendarJobKinds.ApplyCalendarChanges;
}

internal static class CalendarChangeJobRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarChangeJobs()
        {
            builder.AddJob<JobPayload<CalendarChangeRequest>, CalendarChangeJobHandler>(CalendarJobKinds.PreviewCalendarChanges, replaySafe: true,
                createPayload: request => new(request.Source, request.Title, request.Description, CalendarPreviewAdmission.RequireChange(request)),
                progress: (progress, _, result) => progress with
                {
                    CalendarPreviewExpires = result?.GetSection<CalendarPreviewInfo>(CalendarJobs.PreviewExpiresSection)?.Expires
                },
                requestInputType: typeof(CalendarChangeRequest), readPayload: ReadPreview);
            builder.AddJob<JobPayload<Guid>, CalendarChangeJobHandler>(CalendarJobKinds.ApplyCalendarChanges,
                idempotencyKey: request => request.PreviewJobId is { } id ? $"calendar-confirm:{id:N}" : null,
                createPayload: request => new(request.Source, request.Title, request.Description,
                    request.PreviewJobId ?? throw new CalendarChangeRejectedException("Confirm a current calendar preview.")),
                progress: (progress, payload, _) => ProjectApplyProgress(progress, payload), readPayload: ReadApply);
            var services = builder.Builder.Services;
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, CalendarPreviewAdmission>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, CalendarApplyAdmission>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobWriteReceiptPolicy, CalendarWriteReceipts>());
            return builder;
        }
    }

    internal static JobPayload<CalendarChangeRequest> ReadPreview(string json) =>
        JobPayload<CalendarChangeRequest>.Read(json);

    private static JobPayload<Guid> ReadApply(string json) => JobPayload<Guid>.Read(json);

    private static WorkItemProgress ProjectApplyProgress(WorkItemProgress progress, string payload)
    {
        try
        {
            return progress with { ConfirmedCalendarPreviewId = ReadApply(payload).Input };
        }
        catch (JsonException)
        {
            return progress with { Message = $"{progress.Message} The saved job payload could not be read." };
        }
    }
}
