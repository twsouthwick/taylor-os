namespace TayOs.Components.Panes.Messages;

/// <summary>The Messages pane's views, chosen in its rail.</summary>
public enum MessagesView
{
    /// <summary>Recent conversations, newest first.</summary>
    Recent,

    /// <summary>Recent conversations that need a reply or action.</summary>
    NeedsYou,

    /// <summary>Conversations in the digest that are no longer among the recent ones.</summary>
    Older,

    /// <summary>Generated action items.</summary>
    ActionItems,

    /// <summary>Generated topics with summaries.</summary>
    Digest,
}

public static class MessagesViews
{
    public static bool IsConversations(this MessagesView view) => view is MessagesView.Recent or MessagesView.NeedsYou or MessagesView.Older;

    internal static string Label(this MessagesView view) => view switch
    {
        MessagesView.NeedsYou => "Needs you",
        MessagesView.Older => "Older in digest",
        MessagesView.ActionItems => "Action items",
        MessagesView.Digest => "Digest",
        _ => "Recent",
    };
}
