using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskWriteJob(IJobStateStore jobs) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var tasks = UserTasks.Of(context.User);
        SavedTaskWrite? write;
        await using (var db = await tasks.Store.OpenAsync(ct))
        {
            var job = await jobs.Query(db).SingleOrDefaultAsync(job => job.Id == context.Job.Id && job.Kind == TaskJobKinds.Write, ct);
            write = job is null ? null : SavedTaskWrite.Read(job, jobs);
        }
        if (write is null || write.Source.OwnerId != context.User.Id || write.List.AccountAlias != context.Connection?.Alias)
            throw new JobFailedException("task_input_unavailable", "The saved task change could not be read. No change was sent.");

        var result = await tasks.Writes.RunAsync(write.ToRequest(), context.Job.Lease, ct);
        return result switch
        {
            TaskItem => new(new([], [], 1, 0), write.Action switch
            {
                TaskWriteAction.Create => "Task created.",
                TaskWriteAction.Edit => "Task saved.",
                TaskWriteAction.Complete => "Task completed.",
                TaskWriteAction.Reopen => "Task reopened.",
                _ => throw new InvalidOperationException("Invalid task action.")
            }),
            TaskConflict => throw new JobFailedException(TaskJobKinds.WriteConflict,
                "This task changed before your request was saved. Review the current task before trying again."),
            TaskSnapshotChanged => throw new JobFailedException("tasks_source_changed",
                "This task or list is no longer current. Refresh the account and check the task before trying again."),
            TaskAccessLost { Reconnect: true } => throw new JobReconnectException(
                "Reconnect this account in Accounts before changing tasks.", "tasks_reconnect"),
            TaskAccessLost => throw new JobFailedException("task_write_access_required",
                "This account no longer allows task changes. Check Change access in Accounts."),
            TaskOutcomeUnconfirmed => throw new JobFailedException(TaskJobKinds.WriteUnconfirmed,
                "The provider did not confirm this change. Refresh and check the list before submitting another change. This request will not be replayed."),
            TaskWriteUnavailable => throw new JobFailedException("task_write_unavailable",
                "The provider could not be reached. No change was sent."),
            _ => throw new InvalidOperationException("Invalid task write result.")
        };
    }
}

internal sealed class TaskWriteAdmission(IConnectedAccountState accounts, IJobStateStore jobs) : IJobAdmissionPolicy
{
    public JobKind Kind => TaskJobKinds.Write;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        var write = RequireInput(request);
        if (db.CurrentOwnerId != write.Source.OwnerId ||
            !TaskStore.CanWrite(await TaskStore.AccountAsync(accounts, db, write.List.AccountAlias, ct), write.Source))
            throw new InvalidOperationException("Select an owned list on an account with current Tasks write access.");

        return new(write.List.AccountAlias)
        {
            ProtectedInput = JsonSerializer.Serialize(write),
            Payload = JsonSerializer.Serialize(new DashboardJobPayload("Tasks", $"{write.Action} task", null))
        };
    }

    public Task ValidateExistingAsync(TabWorkRequest request, JobState existing, TayOsDbContextBase db, CancellationToken ct)
    {
        if (SavedTaskWrite.Read(existing, jobs) != RequireInput(request))
            throw new InvalidOperationException("This request ID already belongs to a different task change.");
        return Task.CompletedTask;
    }

    private static SavedTaskWrite RequireInput(TabWorkRequest request)
    {
        if (request.Input is not TaskWriteRequest write || request.ConnectionAlias is not { } alias ||
            alias != write.List.AccountAlias || alias != write.Source.AccountAlias || string.IsNullOrEmpty(write.List.ListId) ||
            !(write.Action switch
            {
                TaskWriteAction.Create => write.TaskId is null && write.Version is null && ValidDraft(write.Draft, allowTimed: false),
                TaskWriteAction.Edit => HasTarget(write) && ValidDraft(write.Draft, allowTimed: true),
                TaskWriteAction.Complete or TaskWriteAction.Reopen => HasTarget(write) && write.Draft is null,
                _ => false
            }))
            throw new InvalidOperationException("Select a task or list and provide a valid task change.");
        return SavedTaskWrite.From(write);
    }

    private static bool HasTarget(TaskWriteRequest write) =>
        !string.IsNullOrEmpty(write.TaskId) && !string.IsNullOrEmpty(write.Version);

    private static bool ValidDraft(TaskDraft? draft, bool allowTimed) =>
        !string.IsNullOrWhiteSpace(draft?.Title) &&
        (draft.Due is not { } due || due is DateDue || allowTimed && due is TimedDue);
}

internal sealed record SavedTaskWrite(TaskSourceKey Source, TaskListKey List, TaskWriteAction Action,
    string? TaskId, string? Version, string? Title, string? Notes, DateOnly? DueDate, DateTimeOffset? DueAt)
{
    internal static SavedTaskWrite? Read(JobState job, IJobStateStore jobs) =>
        jobs.TryReadInput(job, out var json) && json is not null ? JsonSerializer.Deserialize<SavedTaskWrite>(json) : null;

    internal static SavedTaskWrite From(TaskWriteRequest request)
    {
        var due = request.Draft?.Due;
        return new(request.Source, request.List, request.Action, request.TaskId, request.Version,
            request.Draft?.Title, request.Draft?.Notes,
            due is { } dateValue && dateValue is DateDue date ? date.Date : null,
            due is { } timedValue && timedValue is TimedDue timed ? timed.At : null);
    }

    internal TaskWriteRequest ToRequest() => new(Source, List, Action,
        Title is null ? null : new(Title, Notes, DueDate is { } date ? new TaskDue(new DateDue(date))
            : DueAt is { } at ? new TaskDue(new TimedDue(at)) : (TaskDue?)null), TaskId, Version);
}
