using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Home;

/// <summary>Creates the user's Home allowlist, bound to that user, and sets it as <c>user.Home</c>.</summary>
internal sealed class HomeUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
        var store = services.GetService<IHomeEntityStore>() ?? services.GetRequiredService<Func<ITayOsUser, IHomeEntityStore>>()(user);
        user.Features.Set<IUserHome>(new UserHome(user, store, services.GetRequiredService<IOwnerChangePublisher>()));
        user.SetAccountAgentToolScope<IHomeStateReader>("Home status", "Home account",
            "Grant Read home status on an account in Connections.");
        return next();
    }
}

internal sealed class UserHome(ITayOsUser user, IHomeEntityStore store, IOwnerChangePublisher changes) : IUserHome
{
    internal IHomeEntityStore Store => store;

    internal static UserHome Of(ITayOsUser user) => user.Features.Get<IUserHome>() as UserHome
        ?? throw new InvalidOperationException("The user's Home allowlist wasn't added by the Home module.");

    public async Task<IReadOnlyList<HomeAccountEntities>> ReadAsync(CancellationToken ct)
    {
        var accounts = await store.ReadAccountsAsync(ct);
        var entities = (await store.ReadEntitiesAsync(null, ct)).ToLookup(entity => entity.AccountAlias, StringComparer.Ordinal);
        return [.. accounts.Select(account => new HomeAccountEntities(account.Alias, account.DisplayName, [.. entities[account.Alias]]))];
    }

    public async Task<IReadOnlyList<HomeEntityMatch>> SearchAsync(string alias, string query, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length is < HomeLimits.MinQueryLength or > HomeLimits.MaxQueryLength || query.Any(char.IsControl))
            throw new ArgumentException($"Enter {HomeLimits.MinQueryLength}–{HomeLimits.MaxQueryLength} characters to search.", nameof(query));

        var (catalog, _) = await CatalogAsync(alias, ct) ?? throw new HomeUnavailableException(false);
        var found = await ReadAsync(() => catalog.SearchAsync(query, HomeLimits.MaxSearchResults, ct), ct);
        var added = (await store.ReadEntitiesAsync(alias, ct)).Select(entity => entity.EntityId).ToHashSet(StringComparer.Ordinal);
        return [.. found.Select(Clean).OfType<HomeEntityInfo>().DistinctBy(entity => entity.EntityId, StringComparer.Ordinal)
            .Take(HomeLimits.MaxSearchResults).Select(entity => new HomeEntityMatch(entity, added.Contains(entity.EntityId)))];
    }

    public async Task<HomeAddResult> AddAsync(string alias, string entityId, bool confirmSensitive, CancellationToken ct)
    {
        if (!HomeEntityIds.IsValid(entityId))
            return HomeAddResult.NotFound;
        if (await CatalogAsync(alias, ct) is not (var catalog, var revision))
            return HomeAddResult.AccessLost;

        // The server describes the entity again, so a stale or altered search result can't skip the sensitive confirmation.
        if (Clean(await ReadAsync(() => catalog.FindAsync(entityId, ct), ct)) is not { } entity || entity.EntityId != entityId)
            return HomeAddResult.NotFound;
        if (entity.IsSensitive && !confirmSensitive)
            return HomeAddResult.NeedsConfirmation;

        // The store rejects the add if the account was reconnected while the old grant was describing the entity.
        var result = await store.AddAsync(alias, revision, entity, null, HomeLimits.MaxEntitiesPerAccount, ct);
        if (result == HomeAddResult.Added)
            changes.Publish(user.Id, HomeChangeTopics.Entities(alias));
        return result;
    }

    public async Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct)
    {
        if (!await store.RemoveAsync(alias, entityId, ct))
            return false;
        changes.Publish(user.Id, HomeChangeTopics.Entities(alias));
        return true;
    }

    public async Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct)
    {
        room = room?.Trim();
        if (room is { Length: > HomeLimits.MaxRoomLength } || room?.Any(char.IsControl) == true)
            throw new ArgumentException($"Enter a room name up to {HomeLimits.MaxRoomLength} characters.", nameof(room));
        if (!await store.SetRoomAsync(alias, entityId, string.IsNullOrEmpty(room) ? null : room, ct))
            return false;
        changes.Publish(user.Id, HomeChangeTopics.Entities(alias));
        return true;
    }

    private async Task<(IHomeEntityCatalog Catalog, Guid Revision)?> CatalogAsync(string alias, CancellationToken ct)
    {
        if ((await store.ReadAccountsAsync(ct)).FirstOrDefault(account => account.Alias == alias) is not { } account)
            return null;
        var (bound, status) = await user.BindAccountAsync(alias, account.Revision, ct);
        return status switch
        {
            AccountGrantBindingStatus.Bound => bound?.Features.Get<IHomeEntityCatalog>() is { } catalog
                ? (catalog, account.Revision)
                : null,
            AccountGrantBindingStatus.ReconnectRequired => throw new HomeUnavailableException(true),
            AccountGrantBindingStatus.ProviderUnavailable => throw new HomeUnavailableException(false),
            _ => null
        };
    }

    private static async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        try
        {
            return await read();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            throw new HomeUnavailableException(true);
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Provider exceptions can carry response data, so only the outcome is passed on.
            throw new HomeUnavailableException(false);
        }
    }

    private static HomeEntityInfo? Clean(HomeEntityInfo? entity) =>
        entity is null || !HomeEntityIds.IsValid(entity.EntityId) ? null : entity with
        {
            Name = HomeText.Clean(entity.Name, HomeLimits.MaxNameLength) ?? entity.EntityId,
            Domain = HomeEntityIds.Domain(entity.EntityId)
        };
}

internal static class HomeEntityIds
{
    /// <summary>Accepts only <c>domain.object_id</c> IDs made of lowercase letters, digits and underscores.</summary>
    public static bool IsValid(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > HomeLimits.MaxEntityIdLength)
            return false;
        var dot = id.IndexOf('.');
        return dot > 0 && dot < id.Length - 1 && dot <= HomeLimits.MaxDomainLength && id.IndexOf('.', dot + 1) < 0
            && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.');
    }

    public static string Domain(string id) => id[..id.IndexOf('.')];
}

internal static class HomeText
{
    /// <summary>Drops control and format characters and trims to <paramref name="max"/> characters. Empty text is null.</summary>
    public static string? Clean(string? text, int max)
    {
        if (text is null)
            return null;
        var clean = new string([.. text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]).Trim();
        if (clean.Length > max)
            clean = clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)].TrimEnd();
        return clean.Length == 0 ? null : clean;
    }
}
