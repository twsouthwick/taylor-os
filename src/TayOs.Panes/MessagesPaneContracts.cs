using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>A connection conversations can come from, with when its Inbox last synced successfully.</summary>
public sealed record PaneMessageConnection(string Alias, string DisplayName, MessageSourceKind Source,
    MessageConnectionState State, DateTimeOffset? LastSyncedAtUtc);

/// <summary>A recent conversation without its message text. Counts cover only the latest synced messages and listed participants.</summary>
public sealed record PaneMessageThread(string Key, string ConnectionAlias, MessageSourceKind Source, string Subject,
    int ParticipantCount, int MessageCount, DateTimeOffset LatestActivity, bool NeedsYou);

public sealed record PaneMessages(IReadOnlyList<PaneMessageConnection> Connections, IReadOnlyList<PaneMessageThread> Threads)
{
    public static PaneMessages Empty { get; } = new([], []);
}

/// <summary>Reads the owner's recent conversations for the Messages pane. It never contacts or changes a provider.</summary>
public interface IMessagesPaneSource
{
    /// <summary>How far back a conversation's latest activity may be to be listed.</summary>
    TimeSpan ActiveWithin { get; }

    Task<PaneMessages> ListRecentAsync(Guid ownerId, CancellationToken ct);
}
