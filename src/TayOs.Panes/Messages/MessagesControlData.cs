using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.Messages;

public sealed record MessagesRailData(MessagesView View, EventCallback<MessagesView> ViewChanged, int RecentCount,
    int NeedsYouCount, int OlderCount, int? OpenActionCount, int? TopicCount,
    IReadOnlyList<PaneMessageConnection> Connections, DateTimeOffset Now);

public sealed record ThreadListData(IReadOnlyList<PaneMessageThread> Threads, IReadOnlyList<PaneMessageConnection> Connections,
    DateTimeOffset Now, string? SelectedKey, EventCallback<PaneMessageThread> OnSelected, string Label, string? Class = null);

/// <param name="Messages">The conversation's saved messages, oldest first; null while they load or when they failed.</param>
public sealed record ThreadDetailData(PaneMessageThread? Thread, PaneMessageConnection? Connection, DateTimeOffset Now,
    PaneDigestThread? Summary, IReadOnlyList<PaneActionItem> ActionItems, Func<PaneActionItem, bool> IsSaving,
    EventCallback<(PaneActionItem Item, PaneActionItemState State)> OnStateChanged,
    IReadOnlyList<PaneThreadMessage>? Messages = null, bool MessagesFailed = false)
{
    /// <summary>A conversation is selected, though <see cref="Thread"/> is null while it loads or when it's unavailable.</summary>
    public bool HasSelection { get; init; }

    public bool Loading { get; init; }

    /// <summary>The selected conversation couldn't be read.</summary>
    public bool Failed { get; init; }
}

public sealed record ActionItemListData(IReadOnlyList<PaneActionItem> Items, Func<PaneActionItem, bool> IsSaving,
    Func<string, bool> CanOpen, EventCallback<string> OnOpenThread,
    EventCallback<(PaneActionItem Item, PaneActionItemState State)> OnStateChanged);

public sealed record DigestTopicsData(PaneMessageDigest Digest, DateTimeOffset Now, Func<string, bool> CanOpen,
    EventCallback<string> OnOpenThread, DigestStatusData Status);

public sealed record DigestStatusData(WorkItemProgress? Job, string? Notice, bool HasDigest, PaneButton? Refresh = null);
