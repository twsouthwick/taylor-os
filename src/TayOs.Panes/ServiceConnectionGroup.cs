using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>A connection group whose rows are registered services rather than saved connections.</summary>
public abstract class ServiceConnectionGroup : IConnectionGroup
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Icon { get; }
    public abstract bool ClaimsService(IntegrationProvider provider);
    public virtual ConnectionAttention? ServiceAttention(IntegrationProviderChoice choice, ConnectionGroupRows? connections) => null;

    IReadOnlyList<ChangeTopic> IConnectionGroup.ChangeTopics => [];
    ConnectionDetail? IConnectionGroup.AddAction => null;
    IReadOnlyList<PaneControl> IConnectionGroup.RowDetail(string itemId) => [];
    Task<ConnectionGroupRows> IConnectionGroup.ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct) =>
        Task.FromResult(new ConnectionGroupRows([], ""));
}
