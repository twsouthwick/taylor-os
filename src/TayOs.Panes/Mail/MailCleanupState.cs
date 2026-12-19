using Microsoft.Extensions.Logging;
using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

/// <summary>A cleanup request the owner sent to Copilot in this view and the job that answers it.</summary>
public sealed class MailCleanupChatTurn(string jobId, string message)
{
    public string JobId { get; } = jobId;
    public string Message { get; } = message;
    // Whether the job list has shown this turn's job; a job missing after that isn't queued any more.
    public bool Seen { get; set; }
    public MailCleanupChatOutcome? Outcome { get; set; }
}

public sealed record MailCleanupChatOutcome(WorkItemStatus Status, TabSummary? Reply, string Message);

/// <summary>
/// Cleanup previews, the Copilot cleanup chat, saved instructions and sender keep rules per mailbox. Only a confirmed
/// ApplyCleanupPlan job moves mail; everything else here changes Taylor OS state.
/// </summary>
public sealed class MailCleanupState(MailPaneSession session)
{
    private readonly Dictionary<string, PaneCleanupPlan?> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<PaneSenderPreference>> _preferences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<PaneCleanupInstruction>> _instructions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MailCleanupChatTurn>> _chatTurns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _drafts = new(StringComparer.Ordinal);

    /// <summary>The plan whose apply the owner is confirming; the second, explicit step before anything moves.</summary>
    public Guid? Confirming { get; set; }
    public bool Applying { get; private set; }
    public string? Message { get; private set; }

    public PaneCleanupPlan? Plan(string alias) => _plans.GetValueOrDefault(alias);
    public IReadOnlyList<PaneSenderPreference> Preferences(string alias) => _preferences.GetValueOrDefault(alias) ?? [];
    public IReadOnlyList<PaneCleanupInstruction> Instructions(string alias) => _instructions.GetValueOrDefault(alias) ?? [];
    public IReadOnlyList<MailCleanupChatTurn> Turns(string alias) => _chatTurns.GetValueOrDefault(alias) ?? [];
    public string Draft(string alias) => _drafts.GetValueOrDefault(alias) ?? string.Empty;
    public void SetDraft(string alias, string text) => _drafts[alias] = text;

    public bool IsActive(string alias, JobKind kind) => session.IsActive(alias, kind);

    public bool RequestPending(string alias) => session.Busy.Contains(alias);

    public bool Busy(string alias) => IsActive(alias, JobKind.BuildCleanupPreview) || IsActive(alias, JobKind.ApplyCleanupPlan)
        || IsActive(alias, JobKind.AgenticCleanupTurn);

    public async Task LoadAsync(IReadOnlyList<PaneInboxMailbox> mailboxes)
    {
        if (session.OwnerId is not Guid ownerId)
        {
            return;
        }
        foreach (var mailbox in mailboxes)
        {
            // Keep rules and saved results are Taylor OS state, shown even while cleanup is off.
            _plans[mailbox.Alias] = await session.Cleanup.GetLatestPlanAsync(ownerId, mailbox.Alias, CancellationToken.None);
            _preferences[mailbox.Alias] = await session.Cleanup.ListPreferencesAsync(ownerId, mailbox.Alias, CancellationToken.None);
            _instructions[mailbox.Alias] = await session.Cleanup.ListInstructionsAsync(ownerId, mailbox.Alias, CancellationToken.None);
        }
    }

    /// <summary>The turn's job if it's still listed, remembering its outcome because finished jobs leave the list.</summary>
    public WorkItemProgress? Observe(MailCleanupChatTurn turn)
    {
        var job = session.Job(turn.JobId);
        if (job is not null)
        {
            turn.Seen = true;
            if (job.IsTerminal)
            {
                turn.Outcome = new MailCleanupChatOutcome(job.Status,
                    job.Status == WorkItemStatus.Completed ? job.Summaries.FirstOrDefault() : null, job.Message);
            }
        }
        return job;
    }

    public static string PreferenceLabel(PaneSenderPreference preference) =>
        preference.KeepAlways ? "Always kept"
        : preference.Learned ? $"Learned: kept after you declined cleanup {preference.Declined} times"
        : $"Declined {preference.Declined}, approved {preference.Approved}";

    public async Task PrepareAsync(PaneInboxMailbox mailbox)
    {
        if (!session.Busy.Add(mailbox.Alias))
        {
            return;
        }
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var job = await session.Orchestrator.QueueAsync(ownerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                $"Prepare cleanup for {mailbox.DisplayName}", Kind: JobKind.BuildCleanupPreview, ConnectionAlias: mailbox.Alias));
            Confirming = null;
            Message = $"{job.Title}: {job.StatusLabel}.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing a cleanup preview.");
            Message = "The preview could not be confirmed. Check Workstreams before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue a cleanup preview.");
            Message = "Could not prepare a preview. Check the account in Accounts.";
        }
        finally
        {
            session.Busy.Remove(mailbox.Alias);
            session.NotifyChanged();
        }
    }

    public async Task ExcludeGroupAsync(PaneCleanupPlan plan, PaneCleanupGroup group, bool keepSender)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var updated = await session.Cleanup.ExcludeGroupAsync(ownerId, plan.Id, group.Key, keepSender, CancellationToken.None);
            Confirming = null;
            Message = updated is null ? "This preview can no longer be changed. Prepare a new preview."
                : keepSender ? "Skipped, and Taylor OS will always keep this sender's mail in this mailbox."
                : "Skipped. Taylor OS learns to keep senders you skip repeatedly.";
            await session.ReloadAsync();
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not update the cleanup preview.");
            Message = "The change could not be saved. Try again.";
            session.NotifyChanged();
        }
    }

    public async Task ApplyAsync(PaneInboxMailbox mailbox, PaneCleanupPlan plan)
    {
        if (Applying || Confirming != plan.Id)
        {
            return;
        }
        Applying = true;
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            // The digest binds the confirmation to exactly the preview shown; any change since rejects it.
            var job = await session.Orchestrator.QueueAsync(ownerId, new TabWorkRequest($"apply:{plan.Id:N}", "mail",
                $"Apply cleanup for {mailbox.DisplayName}", Kind: JobKind.ApplyCleanupPlan, ConnectionAlias: mailbox.Alias,
                PreviewJobId: plan.Id, ConfirmationDigest: plan.Digest));
            Message = $"{job.Title}: {job.StatusLabel}. See Workstreams for progress.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while confirming cleanup.");
            Message = "The confirmation could not be saved. Check Workstreams before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not confirm cleanup.");
            Message = "This preview can't be applied. It may have expired, changed or already run. Prepare a new preview.";
        }
        finally
        {
            Applying = false;
            Confirming = null;
        }
        await session.ReloadAsync();
    }

    public async Task SetUnsubscribeSelectedAsync(PaneCleanupPlan plan, PaneCleanupGroup group, bool selected)
    {
        if (!session.Busy.Add(plan.MailboxAlias)) return;
        Confirming = null;
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var updated = await session.Cleanup.SetUnsubscribeSelectedAsync(ownerId, plan.MailboxAlias, plan.Id, group.Key,
                selected, CancellationToken.None);
            Message = updated is null ? "This preview can no longer be changed. Prepare a new preview." : null;
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not save the unsubscribe selection.");
            Message = "The change could not be saved. Try again.";
        }
        finally
        {
            session.Busy.Remove(plan.MailboxAlias);
        }
        await session.ReloadAsync();
    }

    public async Task ForgetSenderAsync(PaneInboxMailbox mailbox, PaneSenderPreference preference)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            await session.Cleanup.ForgetSenderAsync(ownerId, mailbox.Alias, preference.Sender, CancellationToken.None);
            Message = "Forgotten, including what Taylor OS learned from that sender's mail. It can be suggested for cleanup again.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not forget the sender preference.");
            Message = "The change could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }

    public async Task ResetPreferencesAsync(PaneInboxMailbox mailbox)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var removed = await session.Cleanup.ResetPreferencesAsync(ownerId, mailbox.Alias, CancellationToken.None);
            Message = $"Reset {removed} kept or learned {(removed == 1 ? "sender" : "senders")} for {mailbox.DisplayName}.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not reset sender preferences.");
            Message = "The change could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }

    public async Task SendChatAsync(PaneInboxMailbox mailbox)
    {
        var text = Draft(mailbox.Alias).Trim();
        if (text.Length is 0 or > CleanupChatTurn.MaxMessageLength || !session.Busy.Add(mailbox.Alias))
        {
            return;
        }
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var turns = _chatTurns.TryGetValue(mailbox.Alias, out var existing) ? existing : _chatTurns[mailbox.Alias] = [];
            // Only the owner's own earlier requests carry over; Copilot's earlier replies are never sent back.
            var history = turns.Select(turn => turn.Message).TakeLast(CleanupChatTurn.MaxHistory).ToArray();
            var job = await session.Orchestrator.QueueAsync(ownerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                $"Ask Copilot to clean up {mailbox.DisplayName}", Kind: JobKind.AgenticCleanupTurn, ConnectionAlias: mailbox.Alias)
            {
                CleanupChat = new CleanupChatTurn(text, history)
            });
            turns.Add(new MailCleanupChatTurn(job.Id, text));
            _drafts[mailbox.Alias] = string.Empty;
            Confirming = null;
            Message = null;
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing a cleanup chat turn.");
            Message = "Your request could not be confirmed. Check Workstreams before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue a cleanup chat turn.");
            Message = "Could not ask Copilot. Check the account in Accounts.";
        }
        finally
        {
            session.Busy.Remove(mailbox.Alias);
            session.NotifyChanged();
        }
    }

    public async Task SaveInstructionAsync(PaneInboxMailbox mailbox, bool allMailboxes)
    {
        var text = Draft(mailbox.Alias).Trim();
        if (text.Length == 0)
        {
            return;
        }
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var name = text.Length <= 80 ? text : text[..80];
            var result = await session.Cleanup.SaveInstructionAsync(ownerId, allMailboxes ? null : mailbox.Alias, name, text, CancellationToken.None);
            Message = result switch
            {
                PaneCleanupInstructionResult.Saved => allMailboxes
                    ? "Saved. Copilot will follow this instruction for all your mailboxes."
                    : $"Saved. Copilot will follow this instruction for {mailbox.DisplayName}.",
                PaneCleanupInstructionResult.LimitReached => "You've saved the most instructions allowed here. Delete one first.",
                PaneCleanupInstructionResult.MailboxNotFound => "That mailbox is no longer connected.",
                _ => "Write an instruction of up to 1,000 characters."
            };
            if (result == PaneCleanupInstructionResult.Saved)
            {
                _drafts[mailbox.Alias] = string.Empty;
            }
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not save the cleanup instruction.");
            Message = "The instruction could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }

    public async Task DeleteInstructionAsync(PaneCleanupInstruction instruction)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            Message = await session.Cleanup.DeleteInstructionAsync(ownerId, instruction.Id, CancellationToken.None)
                ? "Deleted. Copilot won't follow that instruction any more." : "That instruction was already deleted.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not delete the cleanup instruction.");
            Message = "The change could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }
}
