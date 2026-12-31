using System.Text.Json;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class ConnectedAccountScopes(IOptions<ConnectedAccountScopeOptions> options)
{
    private readonly ConnectedAccountScopeOptions _options = options.Value;

    public IEnumerable<(AccountAccessDefinition Definition, string[] Scopes, bool IncludesWriteAccess)> Areas(string provider) =>
        _options.Requests.Where(request => request.Provider == provider && SupportsArea(provider, request.Access))
            .GroupBy(request => request.Access)
            .Select(group => (_options.Area(group.Key)!, group.SelectMany(request => request.Scopes).Distinct(StringComparer.Ordinal).ToArray(),
                group.Any(request => request.IncludesWriteAccess)));

    public ConnectedAccountAccess Supported(string provider) =>
        new(Areas(provider).Select(area => area.Definition.Id));

    public ConnectedAccountAccess SupportedForSetup(string provider) =>
        new(_options.Requests.Where(request => request.Provider == provider && SupportsArea(provider, request.Access, includeGrantOnly: false))
            .Select(request => request.Access));

    public bool SupportsArea(string provider, string access, bool includeGrantOnly = true) =>
        _options.Area(access) is not null
            && _options.IncludingReads(new(access)).Ids.All(id => _options.Requests.Any(request =>
                request.Provider == provider && request.Access == id && (includeGrantOnly || !request.GrantOnly)));

    public AccountAccessDefinition? Area(string id) => _options.Area(id);

    public ConnectedAccountAccess IncludingReads(ConnectedAccountAccess access) => _options.IncludingReads(access);

    public bool Allows(string provider, ConnectedAccountAccess access, Type feature) =>
        _options.Requests.Any(request => request.Provider == provider && access.Contains(request.Access)
            && SupportsArea(provider, request.Access)
            && request.Features.Contains(feature));

    /// <summary>Whether any registered scope request, for any provider, names <paramref name="feature"/>.</summary>
    public bool Covers(Type feature) => _options.Requests.Any(request => request.Features.Contains(feature));

    public HashSet<Type> MissingGrants(string provider, ConnectedAccountAccess access) =>
        _options.Requests.Where(request => request.Provider == provider).SelectMany(request => request.Features)
            .Where(feature => !Allows(provider, access, feature)).ToHashSet();

    public string[] Requested(AccountProviderRegistration registration, ConnectedAccountAccess selected) =>
        [.. registration.SignInScopes
            .Concat(Areas(registration.Kind.Id).Where(area => selected.Contains(area.Definition.Id)).SelectMany(area => area.Scopes))
            .Distinct(StringComparer.Ordinal)];

    public ConnectedAccountAccess Granted(JsonElement response, string provider, ConnectedAccountAccess selected) =>
        Granted(response, provider, selected, ' ');

    public ConnectedAccountAccess Granted(JsonElement response, string provider, ConnectedAccountAccess selected, char delimiter)
    {
        selected &= Supported(provider);
        if (!response.TryGetProperty("scope", out var scope))
        {
            return selected;
        }
        if (scope.ValueKind != JsonValueKind.String)
        {
            return ConnectedAccountAccess.None;
        }

        var splitOptions = delimiter == ' ' ? StringSplitOptions.RemoveEmptyEntries
            : StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        var returned = scope.GetString()!.Split(delimiter, splitOptions)
            .Select(value => _options.Normalize(provider, value)).ToHashSet(StringComparer.Ordinal);
        var granted = new ConnectedAccountAccess(Areas(provider)
            .Where(area => area.Scopes.All(returned.Contains))
            .Select(area => area.Definition.Id));
        // Providers may return earlier consent alongside the current request. Honor it only within the current selection.
        return IncludingReads(granted) & selected;
    }
}
