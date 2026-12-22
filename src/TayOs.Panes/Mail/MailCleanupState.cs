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

/// <summary>A finished turn. <paramref name="CardJson"/> is the reply as a card, shown only when it's valid.</summary>
public sealed record MailCleanupChatOutcome(WorkItemStatus Status, TabSummary? Reply, string Message, string? CardJson = null);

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
    public Guid? Confirming { get; private set; }
    public bool Applying { get; private set; }
    public bool UnsubscribeSaving { get; private set; }
    public string? Message { get; private set; }

    public void SetConfirming(Guid? planId)
    {
        if (!Applying && !UnsubscribeSaving)
        {
            Confirming = planId;
        }
    }

    public PaneCleanupPlan? Plan(string alias) => _plans.GetValueOrDefault(alias);
    public IReadOnlyList<PaneSenderPreference> Preferences(string alias) => _preferences.GetValueOrDefault(alias) ?? [];
    public IReadOnlyList<PaneCleanupInstruction> Instructions(string alias) => _instructions.GetValueOrDefault(alias) ?? [];
    public IReadOnlyList<MailCleanupChatTurn> Turns(string alias) => _chatTurns.GetValueOrDefault(alias) ?? [];
    public string Draft(string alias) => _drafts.GetValueOrDefault(alias) ?? string.Empty;
    public void SetDraft(string alias, string text) => _drafts[alias] = text;

    public bool IsActive(string alias, JobKind kind) => session.IsActive(alias, kind);

    public bool RequestPending(string alias) => session.Busy.Contains(alias);

    public bool Busy(string alias) => IsActive(alias, MailJobKinds.BuildCleanupPreview) || IsActive(alias, MailJobKinds.ApplyCleanupPlan)
        || IsActive(alias, MailJobKinds.AgenticCleanupTurn);

    public async Task LoadAsync(IReadOnlyList<PaneInboxMailbox> mailboxes)
    {
        if (!session.SignedIn)
        {
            return;
        }
        foreach (var mailbox in mailboxes)
        {
            // Keep rules and saved results are Taylor OS state, shown even while cleanup is off.
            _plans[mailbox.Alias] = await session.Cleanup.GetLatestPlanAsync(mailbox.Alias, session.Lifetime);
            _preferences[mailbox.Alias] = await session.Cleanup.ListPreferencesAsync(mailbox.Alias, session.Lifetime);
            _instructions[mailbox.Alias] = await session.Cleanup.ListInstructionsAsync(mailbox.Alias, session.Lifetime);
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
                var completed = job.Status == WorkItemStatus.Completed;
                turn.Outcome = new MailCleanupChatOutcome(job.Status, completed ? job.Summaries.FirstOrDefault() : null, job.Message,
                    completed ? job.ResultCardJson : null);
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
            var job = await session.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                $"Prepare cleanup for {mailbox.DisplayName}", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: mailbox.Alias),
                session.Lifetime);
            Confirming = null;
            Message = $"{job.Title}: {job.StatusLabel}.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing a cleanup preview.");
            Message = "The preview could not be confirmed. Check Queue before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue a cleanup preview.");
            Message = "Could not prepare a preview. Check the account in Accounts.";
        }
        finally
        {
            session.Busy.Remove(mailbox.Alias);
            await session.RenderAsync();
        }
    }

    public async Task ExcludeGroupAsync(PaneCleanupPlan plan, PaneCleanupGroup group, bool keepSender)
    {
        try
        {
            var updated = await session.Cleanup.ExcludeGroupAsync(plan.Id, group.Key, keepSender, session.Lifetime);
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
            await session.RenderAsync();
        }
    }

    public async Task SetUnsubscribeSelectedAsync(PaneCleanupPlan plan, PaneCleanupGroup group, bool selected)
    {
        if (Applying || UnsubscribeSaving)
        {
            return;
        }
        UnsubscribeSaving = true;
        Confirming = null;
        Message = null;
        try
        {
            await session.RenderAsync();
            var updated = await session.Cleanup.SetUnsubscribeSelectedAsync(plan.MailboxAlias, plan.Id, group.Key, selected, session.Lifetime);
            Message = updated is null ? "This preview can no longer be changed. Prepare a new preview." : null;
            await session.ReloadAsync();
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not save the unsubscribe choice.");
            Message = "The change could not be saved. Try again.";
        }
        finally
        {
            UnsubscribeSaving = false;
            await session.RenderAsync();
        }
    }

    public async Task ApplyAsync(PaneInboxMailbox mailbox, PaneCleanupPlan plan)
    {
        if (Applying || UnsubscribeSaving || Confirming != plan.Id)
        {
            return;
        }
        Applying = true;
        try
        {
            // The digest binds the confirmation to exactly the preview shown; any change since rejects it.
            var job = await session.Orchestrator.QueueAsync(new TabWorkRequest($"apply:{plan.Id:N}", "mail",
                $"Apply cleanup for {mailbox.DisplayName}", Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: mailbox.Alias,
                PreviewJobId: plan.Id, ConfirmationDigest: plan.Digest), session.Lifetime);
            Message = $"{job.Title}: {job.StatusLabel}. See Queue for progress.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while confirming cleanup.");
            Message = "The confirmation could not be saved. Check Queue before trying again.";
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

    public async Task ForgetSenderAsync(PaneInboxMailbox mailbox, PaneSenderPreference preference)
    {
        try
        {
            await session.Cleanup.ForgetSenderAsync(mailbox.Alias, preference.Sender, session.Lifetime);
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
            var removed = await session.Cleanup.ResetPreferencesAsync(mailbox.Alias, session.Lifetime);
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
            var turns = _chatTurns.TryGetValue(mailbox.Alias, out var existing) ? existing : _chatTurns[mailbox.Alias] = [];
            // Only the owner's own earlier requests carry over; Copilot's earlier replies are never sent back.
            var history = turns.Select(turn => turn.Message).TakeLast(CleanupChatTurn.MaxHistory).ToArray();
            var job = await session.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                $"Ask Copilot to clean up {mailbox.DisplayName}", Kind: MailJobKinds.AgenticCleanupTurn, ConnectionAlias: mailbox.Alias)
            {
                CleanupChat = new CleanupChatTurn(text, history)
            }, session.Lifetime);
            turns.Add(new MailCleanupChatTurn(job.Id, text));
            _drafts[mailbox.Alias] = string.Empty;
            Confirming = null;
            Message = null;
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing a cleanup chat turn.");
            Message = "Your request could not be confirmed. Check Queue before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue a cleanup chat turn.");
            Message = "Could not ask Copilot. Check the account in Accounts.";
        }
        finally
        {
            session.Busy.Remove(mailbox.Alias);
            await session.RenderAsync();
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
            var name = text.Length <= 80 ? text : text[..80];
            var result = await session.Cleanup.SaveInstructionAsync(allMailboxes ? null : mailbox.Alias, name, text, session.Lifetime);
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
            Message = await session.Cleanup.DeleteInstructionAsync(instruction.Id, session.Lifetime)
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
