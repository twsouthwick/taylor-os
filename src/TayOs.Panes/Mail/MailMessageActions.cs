using Microsoft.Extensions.Logging;
using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

/// <summary>
/// Per-message actions from the reading pane: Copilot summaries, similar messages, marking handled and keeping a sender.
/// None of them change the mailbox.
/// </summary>
public sealed class MailMessageActions(MailPaneSession session, MailInboxState inbox)
{
    // The latest summary job the user started for each message in this view.
    private readonly Dictionary<(string Alias, string MessageId), string> _summaries = [];
    private readonly HashSet<(string Alias, string MessageId)> _summarizing = [];
    // "More like this" results per message; null while loading.
    private readonly Dictionary<(string Alias, string MessageId), IReadOnlyList<PaneSimilarMessage>?> _similar = [];

    private static (string, string) Key(PaneInboxMessage message) => (message.MailboxAlias, message.MessageId);

    public bool SimilarityEnabled => session.Inbox.SimilarityEnabled;

    public WorkItemProgress? Summary(PaneInboxMessage message) =>
        _summaries.TryGetValue(Key(message), out var jobId) ? session.Job(jobId) : null;

    public bool IsSummarizing(PaneInboxMessage message) =>
        _summarizing.Contains(Key(message)) || Summary(message) is { IsTerminal: false };

    public bool ShowsSimilar(PaneInboxMessage message) => _similar.ContainsKey(Key(message));

    /// <summary>Whether similar messages were requested, and the matches once loaded (null while loading).</summary>
    public bool TryGetSimilar(PaneInboxMessage message, out IReadOnlyList<PaneSimilarMessage>? matches) =>
        _similar.TryGetValue(Key(message), out matches);

    public async Task SummarizeAsync(PaneInboxMessage message, bool thread)
    {
        var key = Key(message);
        if (!_summarizing.Add(key))
        {
            return;
        }
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            var job = await session.Orchestrator.QueueAsync(ownerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                thread ? "Summarize thread" : "Summarize message", Kind: JobKind.SummarizeMessages,
                ConnectionAlias: message.MailboxAlias, MessageId: message.MessageId, Thread: thread));
            _summaries[key] = job.Id;
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing a message summary.");
            inbox.Message = "The summary could not be confirmed. Check Workstreams before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue a message summary.");
            inbox.Message = "Could not summarize that message. Sync the mailbox and try again.";
        }
        finally
        {
            _summarizing.Remove(key);
            await session.RenderAsync();
        }
    }

    public async Task SetHandledAsync(PaneInboxMessage message, bool handled)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            inbox.Message = await session.Inbox.SetHandledAsync(ownerId, message.MailboxAlias, message.MessageId, handled, CancellationToken.None)
                ? handled ? "Marked handled in Taylor OS. Your mailbox was not changed." : "Moved back. Your mailbox was not changed."
                : "That message is no longer in the saved Inbox.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not save handled state.");
            inbox.Message = "The change could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }

    public async Task KeepSenderAsync(PaneInboxMessage message)
    {
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            inbox.Message = await session.Cleanup.KeepSenderAsync(ownerId, message.MailboxAlias, message.MessageId, CancellationToken.None)
                ? "Taylor OS will always keep this sender's mail in this mailbox. Your mailbox was not changed."
                : "That sender can't be kept; its address is unknown.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not save the keep rule.");
            inbox.Message = "The change could not be saved. Try again.";
        }
        await session.ReloadAsync();
    }

    public async Task ToggleSimilarAsync(PaneInboxMessage message)
    {
        var key = Key(message);
        if (_similar.Remove(key))
        {
            return;
        }
        _similar[key] = null;
        try
        {
            var ownerId = await session.RequireOwnerAsync();
            _similar[key] = await session.Inbox.FindSimilarAsync(ownerId, message.MailboxAlias, message.MessageId, CancellationToken.None);
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not load similar messages.");
            _similar.Remove(key);
            inbox.Message = "Similar messages could not be loaded. Try again.";
        }
        finally
        {
            await session.RenderAsync();
        }
    }
}
