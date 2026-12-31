using TayOs.Media;

namespace TayOs.Components.Panes.Media;

/// <summary>The Media module's on-demand reads, adapted for the Media pane and its Today card.</summary>
public interface IMediaPaneInputs
{
    /// <summary>Each account's continue-watching list, without reading any library.</summary>
    Task<MediaPaneData> ReadContinueWatchingAsync(CancellationToken ct);

    /// <summary>Each account's continue-watching list and every library's recently added titles.</summary>
    Task<MediaPaneData> ReadOverviewAsync(CancellationToken ct);
}

public sealed record MediaPaneData(IReadOnlyList<MediaAccountItems> Accounts, IReadOnlyList<PaneAccessGap> MissingAccess);

/// <summary>A titled row of posters. Each title opens on the owner's media server in a new tab.</summary>
public sealed record MediaShelfModel(string Title, string HeadingId, string AccountAlias, IReadOnlyList<MediaItem> Items,
    string EmptyText);
