using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Mail;

/// <summary>The scoped services and live job list that the Mail pane's state classes share.</summary>
public sealed class MailPaneSession(IAgentOrchestratorService orchestrator, IMailPaneInbox inbox, IMailPaneCleanup cleanup,
    IPaneFailures failures, TimeProvider time, ILogger logger, bool signedIn, CancellationToken lifetime)
{
    public IAgentOrchestratorService Orchestrator { get; } = orchestrator;
    public IMailPaneInbox Inbox { get; } = inbox;
    public IMailPaneCleanup Cleanup { get; } = cleanup;
    public IPaneFailures Failures { get; } = failures;
    public TimeProvider Time { get; } = time;
    public ILogger Logger { get; } = logger;
    public bool SignedIn { get; } = signedIn;
    public CancellationToken Lifetime { get; } = lifetime;

    public IReadOnlyList<WorkItemProgress> WorkItems { get; set; } = [];

    /// <summary>Mailboxes with a queue request in flight, so a second click can't queue the same job twice.</summary>
    public HashSet<string> Busy { get; } = new(StringComparer.Ordinal);

    /// <summary>Reloads the saved Inbox and anything shown from it; set by the pane.</summary>
    public Func<Task> ReloadAsync { get; set; } = () => Task.CompletedTask;

    /// <summary>
    /// Re-renders the whole pane after an action changes what it shows, such as counts and status messages; set by the
    /// pane. Saved data the pane shows reloads through the pane's owner change watches instead.
    /// </summary>
    public Func<Task> RenderAsync { get; set; } = () => Task.CompletedTask;

    public bool IsActive(string alias, JobKind kind) =>
        WorkItems.Any(item => item.Kind == kind && item.ConnectionAlias == alias && !item.IsTerminal);

    public WorkItemProgress? Job(string id) => WorkItems.FirstOrDefault(item => item.Id == id);
}
