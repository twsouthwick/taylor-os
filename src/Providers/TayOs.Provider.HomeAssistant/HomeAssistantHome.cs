using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TayOs.Accounts;
using TayOs.Home;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.HomeAssistant;

internal static class HomeAssistantHome
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Offers Home read access and binds the entity catalog, state reader and area reader on accounts that grant it.
        /// </summary>
        internal ITayOsBuilder AddHomeAssistantHome(AccountProviderKind kind) => tayOs
            .AddCredentialAccountAccess(kind.Id, HomeAccountAccess.ReadId,
                typeof(ICredentialConnectionCheck), typeof(IHomeEntityCatalog), typeof(IHomeStateReader), typeof(IHomeAreaReader))
            .AddFeatureProvider<IAccountFeatureContext, HomeAssistantHomeLink>();
    }
}

internal sealed class HomeAssistantHomeLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<HomeAssistantAccountRow>() is not null)
        {
            context.Bind<IHomeEntityCatalog>(() => new HomeAssistantStates(context.Http));
            context.Bind<IHomeStateReader>(() => new HomeAssistantStates(context.Http));
            // The host exposes its socket connector only while links run, so capture it now for the area reader.
            if (context.Host.Features.Get<ICredentialSocketConnector>() is { } sockets)
                context.Bind<IHomeAreaReader>(() => new HomeAssistantAreas(sockets));
        }
        return next();
    }
}

/// <summary>
/// Reads entities through the REST API, which a non-admin user can call. Search reads <c>/api/states</c> only to match IDs
/// and names: states and other attributes are skipped while parsing and nothing is kept. States are read one entity at a time.
/// </summary>
internal sealed class HomeAssistantStates(HttpClient client) : IHomeEntityCatalog, IHomeStateReader
{
    public async Task<IReadOnlyList<HomeEntityInfo>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        using var response = await SendAsync("api/states", ct);
        if (!response.IsSuccessStatusCode)
            throw new AccountProviderException(AccountProviderFailure.Incomplete);

        var matches = new List<HomeEntityInfo>();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var entity in JsonSerializer.DeserializeAsyncEnumerable<ListedEntity>(stream, cancellationToken: ct))
        {
            if (matches.Count >= limit)
                break;
            if (entity?.EntityId is not { } id || !IsEntityId(id))
                continue;
            var name = entity.Attributes?.FriendlyName;
            if (id.Contains(query, StringComparison.OrdinalIgnoreCase) || name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
                matches.Add(Describe(id, name, entity.Attributes?.DeviceClass));
        }
        return matches;
    }

    public async Task<HomeEntityInfo?> FindAsync(string entityId, CancellationToken ct) =>
        await ReadEntityAsync(entityId, ct) is { } entity ? Describe(entityId, entity.Attributes?.FriendlyName, entity.Attributes?.DeviceClass) : null;

    public async Task<HomeEntityReading> ReadAsync(string entityId, CancellationToken ct)
    {
        if (await ReadEntityAsync(entityId, ct) is not { } entity)
            return HomeEntityReading.Unavailable;
        var info = Describe(entityId, null, entity.Attributes?.DeviceClass);
        if (info.Sensitivity == HomeEntitySensitivity.Presence)
            return new(Presence(info.Domain, entity.State ?? "")) { Sensitivity = info.Sensitivity };
        if (entity.State is not { Length: > 0 } state || state is "unavailable" or "unknown")
            return info.IsSensitive ? HomeEntityReading.Unavailable with { Sensitivity = info.Sensitivity } : HomeEntityReading.Unavailable;
        var unit = info.Sensitivity == HomeEntitySensitivity.Camera ? null : entity.Attributes?.Unit;
        return new(HomeReadingKind.Value, state, unit, entity.LastChanged) { Sensitivity = info.Sensitivity };
    }

    /// <summary>Maps a presence entity's state to Home, Away or Unavailable, so zone names and counts are never returned.</summary>
    private static HomeReadingKind Presence(string domain, string state) => (domain, state) switch
    {
        (_, "unavailable" or "unknown" or "") => HomeReadingKind.Unavailable,
        ("binary_sensor", "on") => HomeReadingKind.Home,
        ("binary_sensor", "off") => HomeReadingKind.Away,
        ("binary_sensor", _) => HomeReadingKind.Unavailable,
        ("zone", _) => int.TryParse(state, out var count) ? count > 0 ? HomeReadingKind.Home : HomeReadingKind.Away
            : HomeReadingKind.Unavailable,
        (_, "home") => HomeReadingKind.Home,
        _ => HomeReadingKind.Away
    };

    private static HomeEntityInfo Describe(string entityId, string? name, string? deviceClass)
    {
        var domain = entityId[..entityId.IndexOf('.')];
        var sensitivity = domain switch
        {
            "person" or "device_tracker" or "zone" => HomeEntitySensitivity.Presence,
            "binary_sensor" when deviceClass is "presence" or "occupancy" => HomeEntitySensitivity.Presence,
            "camera" => HomeEntitySensitivity.Camera,
            _ => HomeEntitySensitivity.None
        };
        return new(entityId, string.IsNullOrWhiteSpace(name) ? entityId : name, domain, sensitivity);
    }

    private async Task<StateEntity?> ReadEntityAsync(string entityId, CancellationToken ct)
    {
        if (!IsEntityId(entityId))
            return null;
        using var response = await SendAsync($"api/states/{entityId}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new AccountProviderException(AccountProviderFailure.Incomplete);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var entity = await JsonSerializer.DeserializeAsync<StateEntity>(stream, cancellationToken: ct);
        return entity?.EntityId == entityId ? entity : null;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct)
    {
        var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        if ((int)response.StatusCode >= 500)
        {
            response.Dispose();
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        return response;
    }

    private static bool IsEntityId(string id)
    {
        var dot = id.IndexOf('.');
        return id.Length <= HomeLimits.MaxEntityIdLength && dot > 0 && dot < id.Length - 1 && id.IndexOf('.', dot + 1) < 0
            && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.');
    }

    // Only these members are read; every other field in the response is skipped while parsing.
    private sealed record ListedEntity(
        [property: JsonPropertyName("entity_id")] string? EntityId,
        [property: JsonPropertyName("attributes")] NameAttributes? Attributes);

    private sealed record NameAttributes(
        [property: JsonPropertyName("friendly_name")] string? FriendlyName,
        [property: JsonPropertyName("device_class")] string? DeviceClass);

    private sealed record StateEntity(
        [property: JsonPropertyName("entity_id")] string? EntityId,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("last_changed")] DateTimeOffset? LastChanged,
        [property: JsonPropertyName("attributes")] StateAttributes? Attributes);

    private sealed record StateAttributes(
        [property: JsonPropertyName("friendly_name")] string? FriendlyName,
        [property: JsonPropertyName("device_class")] string? DeviceClass,
        [property: JsonPropertyName("unit_of_measurement")] string? Unit);
}
