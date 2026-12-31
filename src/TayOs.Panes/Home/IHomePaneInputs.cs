using Microsoft.AspNetCore.Components;
using TayOs.Home;

namespace TayOs.Components.Panes.Home;

/// <summary>The Home module's allowlist and latest states, adapted for the Home panes.</summary>
public interface IHomePaneInputs
{
    Task<HomePaneData> ReadAsync(CancellationToken ct);

    /// <summary>Throws <see cref="HomeUnavailableException"/> when the server can't be searched.</summary>
    Task<IReadOnlyList<HomeEntityMatch>> SearchAsync(string alias, string query, CancellationToken ct);

    /// <summary>Throws <see cref="HomeUnavailableException"/> when the server can't describe the entity.</summary>
    Task<HomeAddResult> AddAsync(string alias, string entityId, bool confirmSensitive, CancellationToken ct);

    Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct);

    Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct);
}

public sealed record HomePaneData(IReadOnlyList<HomeAccountEntities> Accounts, IReadOnlyList<PaneAccessGap> MissingAccess);

public sealed record HomeAccountChoice(string Alias, string Name);

public sealed record HomeSearchControl(IReadOnlyList<HomeAccountChoice> Accounts, string? Alias, string Query, bool Busy,
    EventCallback<string> AliasChanged, EventCallback<string> QueryChanged, EventCallback Submit);

/// <summary>The owner's room label for one entity. <see cref="Area"/> is the Home Assistant area used when it's empty.</summary>
public sealed record HomeRoomControl(string EntityName, string Room, bool Busy, EventCallback<string> RoomChanged,
    EventCallback Save, EventCallback Cancel, string? Area = null);
