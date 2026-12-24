using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public sealed record PaneDestination(string PaneId, string? Section = null, string? Account = null, string? ItemId = null)
{
    public static PaneDestination MailNeedsYou() => new("mail", "needs-you");

    /// <summary>One saved message in the named mailbox, by its provider message ID.</summary>
    public static PaneDestination MailMessage(string mailbox, string messageId) => new("mail", Account: mailbox, ItemId: messageId);

    public static PaneDestination MailBriefing(string? mailbox = null) => new("mail", "briefing", mailbox);

    public static PaneDestination WorkstreamJob(string jobId) => new("workstreams", ItemId: jobId);
}

public sealed record PaneNavigation(PaneDestination Current, EventCallback<PaneDestination> Navigate);
