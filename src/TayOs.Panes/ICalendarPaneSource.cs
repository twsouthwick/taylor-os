using TayOs.Accounts;
using TayOs.Services;

namespace TayOs.Components.Panes;

public interface ICalendarPaneSource
{
    Task<CalendarAccount[]> ReadAsync(CancellationToken ct);
    Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct);
    Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    Task<IReadOnlyList<PaneAccessGap>> ReadMissingReadAccessAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaneAccessGap>>([]);
}

public sealed record PaneAccessGap(string Alias, string DisplayName, ConnectedAccountAccess Access, string? AccessLabel = null);
