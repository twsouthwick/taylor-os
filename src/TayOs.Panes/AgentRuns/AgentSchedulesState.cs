using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.AgentRuns;

/// <summary>The owner's agent schedules, the open editor draft and the pending enable or removal confirmation.</summary>
internal sealed class AgentSchedulesState(IAgentSchedules schedules, IPaneFailures failures, ILogger logger,
    CancellationToken lifetime)
{
    private int _loadVersion;

    public AgentSchedulesPage? Page { get; private set; }
    public AgentScheduleDraft? Draft { get; private set; }
    public AgentSchedulePreview? Preview { get; private set; }
    public Guid? Enabling { get; private set; }
    public Guid? Removing { get; private set; }
    public string? LoadError { get; private set; }
    public string? Notice { get; private set; }
    public PaneStateKind NoticeKind { get; private set; }
    public bool Approved { get; private set; }
    public bool Busy { get; private set; }

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var page = await schedules.LoadAsync(lifetime);
            if (version == _loadVersion)
            {
                var before = Find(Page, Enabling);
                var after = Find(page, Enabling);
                if (after?.Draft.Revision != before?.Draft.Revision || Page?.RunBlocked != page.RunBlocked
                    || Agent(Page, before) != Agent(page, after))
                {
                    Approved = false;
                }
                if (after is not { Enabled: false })
                {
                    Enabling = null;
                }
                Page = page;
                LoadError = null;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (AgentScheduleException error)
        {
            if (version == _loadVersion) LoadError = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not load agent schedules ({ExceptionType}).", error.GetType().Name);
            if (version == _loadVersion) LoadError = "Schedules are temporarily unavailable.";
        }
    }

    // Approval covers what the owner saw, including whether the agent can view images.
    private static (bool ViewsImages, string? Revision, bool NeedsReview)? Agent(AgentSchedulesPage? page, AgentScheduleCard? schedule) =>
        page?.Agents.FirstOrDefault(agent => agent.Key == schedule?.Draft.AgentKey) is { } choice
            ? (choice.ViewsImages, choice.Revision, choice.NeedsReview) : null;

    private static AgentScheduleCard? Find(AgentSchedulesPage? page, Guid? id) =>
        id is null ? null : page?.Schedules.FirstOrDefault(schedule => schedule.Draft.Id == id);

    public void Create() => Edit(new(null, null, "", "", "UTC", new Dictionary<string, string>()));

    public void Edit(AgentScheduleDraft draft)
    {
        Draft = draft;
        Preview = null;
        Enabling = Removing = null;
        Approved = false;
        Notice = null;
    }

    /// <summary>Changes the open draft. A changed cron expression or time zone clears the previewed times.</summary>
    public void Update(Func<AgentScheduleDraft, AgentScheduleDraft> change)
    {
        if (Draft is not { } current) return;
        var draft = change(current);
        if (current.Cron != draft.Cron || current.TimeZone != draft.TimeZone) Preview = null;
        Draft = draft;
    }

    public void CancelEdit()
    {
        Draft = null;
        Preview = null;
    }

    public void StartEnable(AgentScheduleDraft draft)
    {
        Enabling = draft.Id;
        Removing = null;
        Approved = false;
        Notice = null;
    }

    public void CancelEnable() => Enabling = null;

    public void StartRemove(AgentScheduleDraft draft)
    {
        Removing = draft.Id;
        Enabling = null;
        Approved = false;
        Notice = null;
    }

    public void CancelRemove() => Removing = null;

    public void Approve(bool approved) => Approved = approved;

    public Task PreviewAsync() => PerformAsync(async ct =>
    {
        if (Draft is { } draft) Preview = await schedules.PreviewAsync(draft.Cron, draft.TimeZone, ct);
    });

    public Task SaveAsync() => PerformAsync(async ct =>
    {
        if (Draft is not { } draft) return;
        await schedules.SaveAsync(draft, ct);
        Draft = null;
        Preview = null;
        Notice = "Schedule saved and paused. Review its times and enable it to start scheduled runs.";
        await LoadAsync();
    });

    public Task EnableAsync(AgentScheduleDraft draft) => PerformAsync(async ct =>
    {
        var approved = Approved;
        Approved = false;
        var reviewed = Page?.Agents.FirstOrDefault(agent => agent.Key == draft.AgentKey)?.Revision;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, approved, ct, reviewed);
        Enabling = null;
        Notice = "Schedule enabled.";
        await LoadAsync();
    });

    public Task PauseAsync(AgentScheduleDraft draft) => PerformAsync(async ct =>
    {
        await schedules.PauseAsync(draft.Id!.Value, draft.Revision!.Value, ct);
        Notice = "Schedule paused. Runs it already started can still be cancelled in run history.";
        await LoadAsync();
    });

    public Task RemoveAsync(AgentScheduleDraft draft) => PerformAsync(async ct =>
    {
        await schedules.RemoveAsync(draft.Id!.Value, draft.Revision!.Value, ct);
        Removing = null;
        Notice = "Schedule removed.";
        await LoadAsync();
    });

    private async Task PerformAsync(Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        Busy = true;
        Notice = null;
        NoticeKind = PaneStateKind.Notice;
        try
        {
            await action(lifetime);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (AgentScheduleException error)
        {
            NoticeKind = PaneStateKind.Error;
            Notice = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not confirm schedule operation ({ExceptionType}).", error.GetType().Name);
            NoticeKind = PaneStateKind.Error;
            Notice = "Couldn't confirm the operation. Refresh the schedules before trying again.";
        }
        finally
        {
            Busy = false;
        }
    }
}
