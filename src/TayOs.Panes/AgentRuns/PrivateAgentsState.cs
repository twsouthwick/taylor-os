using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.AgentRuns;

/// <summary>The owner's private agents, the selected agent and the unsaved draft, which survive view changes and reloads.</summary>
internal sealed class PrivateAgentsState(IPrivateAgentsPaneSource agents, IPaneFailures failures, ILogger logger,
    Func<Guid, Task> onStarted, CancellationToken lifetime)
{
    private int _loadVersion;

    public PrivateAgentsPage? Page { get; private set; }
    public PrivateAgentDraft? Draft { get; private set; }
    public Guid? SelectedId { get; private set; }
    public string? LoadError { get; private set; }
    public string? Notice { get; private set; }
    public PaneStateKind NoticeKind { get; private set; }
    public bool Approved { get; private set; }
    public bool ConfirmArchive { get; private set; }
    public bool Busy { get; private set; }

    public PrivateAgentCard? Selected => Page?.Agents.FirstOrDefault(agent => agent.Draft.Id == SelectedId);

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var page = await agents.LoadAsync(lifetime);
            if (version == _loadVersion)
            {
                var previous = Selected;
                var priorBlocker = Page?.RunBlocked;
                Page = page;
                LoadError = null;
                if (previous?.Draft.Revision != Selected?.Draft.Revision || Selected is { Archived: true })
                {
                    Approved = ConfirmArchive = false;
                }
                if (priorBlocker != page.RunBlocked || Selected is { UnavailableTools.Count: > 0 })
                {
                    Approved = false;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (PrivateAgentPaneException error)
        {
            if (version == _loadVersion) LoadError = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not load private agents ({ExceptionType}).", error.GetType().Name);
            if (version == _loadVersion) LoadError = "Your agents are temporarily unavailable.";
        }
    }

    /// <summary>Opens a draft copied from a built-in agent, unless another draft or action is still open.</summary>
    public Task CopyAsync(BuiltInAgentCopy copy)
    {
        if (Draft is not null)
        {
            NoticeKind = PaneStateKind.Notice;
            Notice = "Save or cancel the current draft before copying another agent.";
            return Task.CompletedTask;
        }
        if (Busy)
        {
            NoticeKind = PaneStateKind.Notice;
            Notice = "Wait for the current agent action to finish before copying another agent.";
            return Task.CompletedTask;
        }
        return PerformAsync(async ct => Edit(await agents.PrepareCopyAsync(copy, ct)));
    }

    public void Select(Guid id)
    {
        SelectedId = id;
        Approved = ConfirmArchive = false;
        Notice = null;
    }

    public void Create() => Edit(new(null, null, "", "", []));

    public void Duplicate(PrivateAgentDraft draft) => Edit(draft with { Id = null, Revision = null });

    public void Edit(PrivateAgentDraft draft)
    {
        Draft = draft;
        Approved = ConfirmArchive = false;
        Notice = null;
    }

    public void Update(Func<PrivateAgentDraft, PrivateAgentDraft> change)
    {
        if (Draft is { } draft) Draft = change(draft);
    }

    public void CancelEdit()
    {
        Draft = null;
        Notice = null;
    }

    public void Approve(bool approved) => Approved = approved;

    public void StartArchive(bool confirm) => ConfirmArchive = confirm;

    public Task SaveAsync() => PerformAsync(async ct =>
    {
        if (Draft is not { } draft) return;
        await agents.SaveAsync(draft, ct);
        Draft = null;
        Notice = "Private agent revision saved.";
        await LoadAsync();
    });

    // The shown revision is sent, so a definition changed elsewhere since it was read isn't archived or run unseen.
    public Task ArchiveAsync(Guid id, int revision) => PerformAsync(async ct =>
    {
        Approved = false;
        await agents.ArchiveAsync(id, revision, ct);
        ConfirmArchive = false;
        Notice = "Agent archived.";
        await LoadAsync();
    });

    public Task StartAsync(Guid id, int revision) => PerformAsync(async ct =>
    {
        var approved = Approved;
        Approved = false;
        var run = await agents.StartAsync(id, revision, approved, ct);
        await onStarted(run);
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
        catch (PrivateAgentPaneException error)
        {
            NoticeKind = PaneStateKind.Error;
            Notice = error.Message;
        }
        catch (Exception error) when (failures.IsTransient(error))
        {
            logger.LogWarning("Could not confirm private agent operation ({ExceptionType}).", error.GetType().Name);
            NoticeKind = PaneStateKind.Error;
            Notice = "Couldn't confirm the operation. Refresh your agents and check run history before trying again.";
        }
        finally
        {
            Busy = false;
        }
    }
}
