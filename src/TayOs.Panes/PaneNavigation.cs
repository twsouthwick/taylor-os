using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public sealed record PaneDestination(string PaneId, string? Section = null, string? Account = null, string? ItemId = null)
{
    public static PaneDestination MailNeedsYou(string? mailbox = null, string? messageId = null) =>
        new("mail", "needs-you", mailbox, messageId);

    public static PaneDestination MailBriefing(string? mailbox = null) => new("mail", "briefing", mailbox);

    public static PaneDestination WorkstreamJob(string jobId) => new("workstreams", ItemId: jobId);
}

public sealed record PaneNavigation(PaneDestination Current, EventCallback<PaneDestination> Navigate);
