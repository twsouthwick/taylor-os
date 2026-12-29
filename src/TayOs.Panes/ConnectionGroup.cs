using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>Owner-supplied saved connections and their controls. Register groups in display order.</summary>
public interface IConnectionGroup
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    IReadOnlyList<ChangeTopic> ChangeTopics { get; }
    Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct);
    ConnectionDetail? AddAction { get; }
    /// <summary>One-line description of this group's action in the Add connection chooser.</summary>
    string? AddDescription => null;
    ConnectionDetail? GroupDetail => null;
    IReadOnlyList<PaneControl> RowDetail(string itemId);
    /// <summary>Whether this group owns the display and setup of a registered integration.</summary>
    bool ClaimsService(IntegrationProvider provider) => false;
    /// <summary>Why a disabled service is needed, or null if it does not need the owner's attention.</summary>
    ConnectionAttention? ServiceAttention(ITayOsUser user, IntegrationProviderChoice choice) => null;
    IReadOnlyList<ChangeTopic> ServiceAttentionTopics => [];
    Task<ConnectionAttention?> ReadServiceAttentionAsync(ITayOsUser user, IntegrationProviderChoice choice, CancellationToken ct) =>
        Task.FromResult<ConnectionAttention?>(null);

    /// <summary>How a narrow pane shows the selected detail. Use <see cref="PaneDetailPresentation.TallSheet"/> for longer tasks.</summary>
    PaneDetailPresentation Presentation(ConnectionSelection selection) => PaneDetailPresentation.Sheet;
}

public sealed record ConnectionRow(string Id, string Title, string Subtitle, ConnectionAttention? Attention = null);

public sealed record ConnectionAttention(string Label, string Reason);

public sealed record ConnectionGroupRows(IReadOnlyList<ConnectionRow> Rows, string CountLabel)
{
    public static ConnectionGroupRows Saved(IReadOnlyList<ConnectionRow> rows) =>
        new(rows, rows.Count == 0 ? "None yet" : $"{rows.Count} saved");
}

public sealed record ConnectionDetail(string Title, IReadOnlyList<PaneControl> Controls);

/// <summary>Enumerates registered groups in display order. Each group can be read independently.</summary>
public sealed class ConnectionGroups(IEnumerable<IConnectionGroup> groups)
{
    public IReadOnlyList<IConnectionGroup> InOrder { get; } = [.. groups];

    public static IEnumerable<(string GroupId, ConnectionRow Row)> Attention(
        IEnumerable<(string GroupId, ConnectionGroupRows Content)> groups) =>
        groups.SelectMany(group => group.Content.Rows.Where(row => row.Attention is not null)
            .Select(row => (group.GroupId, row)));
}

public enum ConnectionDetailKind { Row, Group, Add, Service }

public sealed record ConnectionSelection(ConnectionDetailKind Kind, string? ItemId = null);

public sealed record ConnectionAddResult(PaneDestination Destination, string Confirmation);

internal sealed record OwnedConnectionControl<TPane>(string Key, ConnectionSelection Selection)
    : PaneControl(Key, PaneRegion.Detail), PaneControl.ComponentControl where TPane : ControlPane
{
    Type PaneControl.ComponentControl.Type => typeof(TPane);
    object? PaneControl.ComponentControl.Model => null;
    IEnumerable<KeyValuePair<string, object?>> PaneControl.ComponentControl.Parameters =>
        [new(nameof(ControlPane.ConnectionDetailSelection), Selection)];
}
