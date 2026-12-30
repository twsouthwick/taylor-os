using System.Text.Json;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class ConnectedAccountScopes(IOptions<ConnectedAccountScopeOptions> options)
{
    private readonly ConnectedAccountScopeRequest[] _requests = [.. options.Value.Requests];

    public IEnumerable<(ConnectedAccountAccess Access, string[] Scopes)> Areas(string provider) =>
        _requests.Where(request => request.Provider == provider)
            .GroupBy(request => request.Access)
            .Select(group => (group.Key, group.SelectMany(request => request.Scopes).Distinct(StringComparer.Ordinal).ToArray()));

    public ConnectedAccountAccess Supported(string provider) =>
        Areas(provider).Aggregate(ConnectedAccountAccess.None, (all, area) => all | area.Access);

    public bool SupportsArea(string provider, ConnectedAccountAccess access) =>
        _requests.Any(request => request.Provider == provider && request.Access == access);

    public string? AreaLabel(ConnectedAccountAccess access) => options.Value.AccessAreaLabel(access);

    public bool Allows(string provider, ConnectedAccountAccess access, Type feature) =>
        _requests.Any(request => request.Provider == provider && access.HasFlag(request.Access)
            && request.Features.Contains(feature));

    /// <summary>Whether any registered scope request, for any provider, names <paramref name="feature"/>.</summary>
    public bool Covers(Type feature) => _requests.Any(request => request.Features.Contains(feature));

    public HashSet<Type> MissingGrants(string provider, ConnectedAccountAccess access) =>
        _requests.Where(request => request.Provider == provider).SelectMany(request => request.Features)
            .Where(feature => !Allows(provider, access, feature)).ToHashSet();

    public string[] Requested(AccountProviderRegistration registration, ConnectedAccountAccess selected) =>
        [.. registration.SignInScopes
            .Concat(Areas(registration.Kind.Id).Where(area => selected.HasFlag(area.Access)).SelectMany(area => area.Scopes))
            .Distinct(StringComparer.Ordinal)];

    public ConnectedAccountAccess Granted(JsonElement response, string provider, ConnectedAccountAccess selected)
    {
        if (!response.TryGetProperty("scope", out var scope))
        {
            return selected;
        }
        if (scope.ValueKind != JsonValueKind.String)
        {
            return ConnectedAccountAccess.None;
        }

        var returned = scope.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => options.Value.Normalize(provider, value)).ToHashSet(StringComparer.Ordinal);
        var granted = Areas(provider)
            .Where(area => area.Scopes.All(returned.Contains))
            .Aggregate(ConnectedAccountAccess.None, (access, area) => access | area.Access);
        // Providers may return earlier consent alongside the current request. Honor it only within the current selection.
        return granted.IncludingReads() & selected;
    }
}
