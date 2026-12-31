using TayOs.Models;
using TayOs.Services;

namespace TayOs.Home;

/// <summary>
/// How private an entity's state is. Presence entities (people, device trackers, presence and occupancy sensors) show only
/// Home, Away or Unavailable; camera entities show only their state. Both need the owner's extra confirmation to add, and
/// neither is ever sent to a model.
/// </summary>
public enum HomeEntitySensitivity { None, Presence, Camera }

/// <summary>An entity the provider found. The name is untrusted provider text.</summary>
public sealed record HomeEntityInfo(string EntityId, string Name, string Domain, HomeEntitySensitivity Sensitivity)
{
    public bool IsSensitive => Sensitivity != HomeEntitySensitivity.None;
}

/// <summary>Searches the server's entities by ID or name, without reading or keeping their states.</summary>
public interface IHomeEntityCatalog
{
    /// <summary>Returns at most <paramref name="limit"/> matches. Nothing else from the server's response is kept.</summary>
    Task<IReadOnlyList<HomeEntityInfo>> SearchAsync(string query, int limit, CancellationToken ct);

    /// <summary>Describes one entity, or returns null when the server doesn't have it.</summary>
    Task<HomeEntityInfo?> FindAsync(string entityId, CancellationToken ct);
}

public enum HomeReadingKind { Value, Home, Away, Unavailable }

/// <summary>
/// One entity's current state. A presence entity's reading is only <see cref="HomeReadingKind.Home"/>,
/// <see cref="HomeReadingKind.Away"/> or <see cref="HomeReadingKind.Unavailable"/>, with no value, unit or time.
/// The value and unit are untrusted provider text.
/// </summary>
public sealed record HomeEntityReading(HomeReadingKind Kind, string? Value = null, string? Unit = null,
    DateTimeOffset? LastChanged = null)
{
    /// <summary>The provider's current classification, including when a sensitive entity's state is unavailable.</summary>
    public HomeEntitySensitivity Sensitivity { get; init; }

    public static HomeEntityReading Unavailable { get; } = new(HomeReadingKind.Unavailable);
}

/// <summary>Reads the state of one entity at a time. It never changes an entity.</summary>
public interface IHomeStateReader
{
    /// <summary>Returns <see cref="HomeEntityReading.Unavailable"/> when the server doesn't have the entity.</summary>
    Task<HomeEntityReading> ReadAsync(string entityId, CancellationToken ct);
}

/// <summary>
/// Looks up the Home Assistant area of each listed entity: the entity's own area, or else its device's. The registries are
/// read only for this call and nothing else from them is kept.
/// </summary>
public interface IHomeAreaReader
{
    /// <summary>Returns the area name of each listed entity that has one. Entities without an area are left out.</summary>
    Task<IReadOnlyDictionary<string, string>> ReadAreasAsync(IReadOnlyCollection<string> entityIds, CancellationToken ct);
}

/// <summary>How the latest refresh of an account's entities went.</summary>
public enum HomeSourceStatus { Fresh, Unavailable, Reconnect }

/// <summary>An entity's latest saved reading, overwritten by each refresh.</summary>
public sealed record HomeEntityState(HomeReadingKind Kind, string? Value, string? Unit, DateTimeOffset? LastChanged,
    DateTimeOffset ReadAt, HomeSourceStatus Status);

/// <summary>
/// An allowlisted entity. <see cref="Room"/> is the owner's label and <see cref="Area"/> the last Home Assistant area found
/// for it; <see cref="Group"/> prefers the label, then the area, then "Other".
/// </summary>
public sealed record HomeEntity(string AccountAlias, string EntityId, string Name, string Domain, string? Room,
    HomeEntitySensitivity Sensitivity, HomeEntityState? State, string? Area = null, DateTimeOffset? AreaCheckedAt = null)
{
    public bool IsSensitive => Sensitivity != HomeEntitySensitivity.None;

    public string Group => Room ?? Area ?? HomeLimits.OtherRoom;
}

/// <summary>An owner's account with Home read access and the entities chosen on it.</summary>
public sealed record HomeAccountEntities(string Alias, string DisplayName, IReadOnlyList<HomeEntity> Entities);

/// <summary>A search result, and whether it's already on the account's allowlist.</summary>
public sealed record HomeEntityMatch(HomeEntityInfo Entity, bool Added);

/// <summary>
/// <see cref="ConnectionChanged"/> means the account was reconnected after the server described the entity, so nothing was
/// saved.
/// </summary>
public enum HomeAddResult { Added, AlreadyAdded, LimitReached, NeedsConfirmation, NotFound, AccessLost, ConnectionChanged }

/// <summary>An owner's account with Home read access.</summary>
public sealed record HomeAccount(string Alias, string DisplayName, Guid Revision);

/// <summary>The refresh attempt whose job lease must still be held when its readings or status are saved.</summary>
public sealed record HomeJobFence(Guid OwnerId, Guid JobId, Guid? LeaseToken);

/// <summary>
/// Whether a refresh's write was saved. <see cref="SourceChanged"/> means the account lost Home read access or was reconnected;
/// <see cref="LeaseLost"/> means a newer attempt owns the job.
/// </summary>
public enum HomeRecordResult { Saved, SourceChanged, LeaseLost }

/// <summary>A refresh's reading of one allowlisted entity.</summary>
public sealed record HomeStateRecord(string EntityId, HomeEntityReading Reading, DateTimeOffset ReadAt);

/// <summary>
/// The opened owner's saved Home allowlist and latest states. Every method is scoped to that owner and to accounts that
/// still have Home read access. It never contacts a provider.
/// </summary>
public interface IHomeEntityStore
{
    Task<IReadOnlyList<HomeAccount>> ReadAccountsAsync(CancellationToken ct);

    /// <summary>The account's allowlist with each entity's latest state, or every account's when <paramref name="alias"/> is null.</summary>
    Task<IReadOnlyList<HomeEntity>> ReadEntitiesAsync(string? alias, CancellationToken ct);

    /// <summary>
    /// Adds the entity unless it's already there, the account already has <paramref name="limit"/> entities, or its grant
    /// changed from <paramref name="revision"/>, the grant the entity was described through.
    /// </summary>
    Task<HomeAddResult> AddAsync(string alias, Guid revision, HomeEntityInfo entity, string? room, int limit, CancellationToken ct);

    Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct);

    Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct);

    /// <summary>
    /// Replaces the latest state of each listed entity still on the allowlist. Saves nothing when the account lost Home read
    /// access, its grant changed from <paramref name="revision"/>, or the attempt no longer holds <paramref name="fence"/>.
    /// </summary>
    Task<HomeRecordResult> RecordStatesAsync(string alias, Guid revision, HomeJobFence fence, IReadOnlyList<HomeStateRecord> states,
        CancellationToken ct);

    /// <summary>
    /// Marks every saved state on the account with a failed refresh's status, keeping the last values. It's fenced like
    /// <see cref="RecordStatesAsync"/>.
    /// </summary>
    Task<HomeRecordResult> MarkStatusAsync(string alias, Guid revision, HomeJobFence fence, HomeSourceStatus status,
        CancellationToken ct);

    /// <summary>
    /// Saves the area found for each listed entity still on the allowlist, null for none, and marks it checked at
    /// <paramref name="checkedAt"/>. When <paramref name="areas"/> is null the lookup failed: every entity on the account
    /// keeps its last area and is marked checked, so the next scheduled lookup waits. It's fenced like
    /// <see cref="RecordStatesAsync"/>.
    /// </summary>
    Task<HomeRecordResult> RecordAreasAsync(string alias, Guid revision, HomeJobFence fence,
        IReadOnlyDictionary<string, string?>? areas, DateTimeOffset checkedAt, CancellationToken ct);

    /// <summary>Marks every entity on the account as due an area lookup, so the next refresh looks areas up.</summary>
    Task RequestAreaCheckAsync(string alias, CancellationToken ct);
}

/// <summary>The owner couldn't reach their Home Assistant server, or it rejected the saved token.</summary>
public sealed class HomeUnavailableException(bool reconnect) : Exception(reconnect
    ? "Home Assistant rejected the saved access token."
    : "Home Assistant is unavailable.")
{
    public bool Reconnect { get; } = reconnect;
}

/// <summary>The user's chosen Home entities and their latest states, which the Home module adds. Read it with <c>user.Home</c>.</summary>
public interface IUserHome
{
    Task<IReadOnlyList<HomeAccountEntities>> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Searches the account's server for entities whose ID or name contains <paramref name="query"/>. Throws
    /// <see cref="HomeUnavailableException"/> when the server can't be read.
    /// </summary>
    Task<IReadOnlyList<HomeEntityMatch>> SearchAsync(string alias, string query, CancellationToken ct);

    /// <summary>
    /// Adds an entity the server still has. A sensitive entity is added only when <paramref name="confirmSensitive"/> is set.
    /// </summary>
    Task<HomeAddResult> AddAsync(string alias, string entityId, bool confirmSensitive, CancellationToken ct);

    Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct);

    /// <summary>Sets the owner's room label; an empty label moves the entity to "Other".</summary>
    Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct);
}

public static class HomeUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserHome Home => user.Features.Get<IUserHome>()
            ?? throw new InvalidOperationException("Home isn't available for this user.");
    }
}

public static class HomeLimits
{
    public const int MaxEntitiesPerAccount = 50;
    public const int MaxSearchResults = 25;
    public const int MinQueryLength = 2;
    public const int MaxQueryLength = 100;
    public const int MaxEntityIdLength = 255;
    public const int MaxNameLength = 100;
    public const int MaxDomainLength = 64;
    public const int MaxRoomLength = 60;
    public const int MaxAreaLength = 60;
    public const int MaxValueLength = 255;
    public const int MaxUnitLength = 32;
    public const string OtherRoom = "Other";

    /// <summary>A state older than this is shown as stale.</summary>
    public static TimeSpan StaleAfter { get; } = TimeSpan.FromMinutes(15);

    /// <summary>A scheduled refresh looks areas up again once any entity's area is older than this.</summary>
    public static TimeSpan AreaCheckInterval { get; } = TimeSpan.FromHours(1);
}

public static class HomeJobKinds
{
    public static JobKind Refresh { get; } = new("RefreshHome");
}

public static class HomeChangeTopics
{
    public static ChangeTopic Entities(string? accountAlias = null) => new("home.entities", accountAlias);
}
