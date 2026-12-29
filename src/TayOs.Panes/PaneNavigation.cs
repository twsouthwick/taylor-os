using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public sealed record PaneDestination(string PaneId, string? Section = null, string? Account = null, string? ItemId = null)
{
    internal string? ServiceId { get; init; }
    public string? SubItemId { get; init; }

    /// <summary>The Mail section that holds Taylor OS's triage folders, briefing and cleanup.</summary>
    public const string MailAnalysis = "analysis";

    /// <summary>Mail's Analysis tab, open on its Needs you folder.</summary>
    public static PaneDestination MailNeedsYou() => new("mail", MailAnalysis);

    /// <summary>One saved message in the named mailbox, by its provider message ID, in Mail's plain Inbox.</summary>
    public static PaneDestination MailMessage(string mailbox, string messageId) => new("mail", Account: mailbox, ItemId: messageId);

    /// <summary>One saved message opened from triage, in its triage folder on Mail's Analysis tab.</summary>
    public static PaneDestination MailAnalysisMessage(string mailbox, string messageId) =>
        new("mail", MailAnalysis, mailbox, messageId);

    /// <summary>The Briefing view on Mail's Analysis tab.</summary>
    public const string MailBriefingSection = "briefing";

    public static PaneDestination MailBriefing(string? mailbox = null) => new("mail", MailBriefingSection, mailbox);

    public static PaneDestination WorkstreamJob(string jobId) => new("workstreams", ItemId: jobId);
}

public sealed record PaneNavigation(PaneDestination Current, EventCallback<PaneDestination> Navigate);
