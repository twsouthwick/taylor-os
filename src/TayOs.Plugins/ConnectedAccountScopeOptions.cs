using TayOs.Accounts;

namespace TayOs.Plugins;

public sealed record ConnectedAccountScopeRequest(
    string Provider, string Access, IReadOnlyList<string> Scopes, IReadOnlyList<Type> Features, bool IncludesWriteAccess)
{
    public bool GrantOnly { get; init; }
}

public sealed class ConnectedAccountScopeOptions
{
    private readonly List<ConnectedAccountScopeRequest> _requests = [];
    private readonly Dictionary<string, AccountAccessDefinition> _accessAreas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<string, string>> _normalizers = new(StringComparer.Ordinal);

    public IReadOnlyList<ConnectedAccountScopeRequest> Requests => _requests;

    public void RegisterAccessArea(AccountAccessDefinition definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Label);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Help);
        if (!AccountAccessDefinition.IsValidId(definition.Id)
            || definition.WriteId is { } writeId && (!AccountAccessDefinition.IsValidId(writeId) || writeId == definition.Id))
        {
            throw new ArgumentException("Register a valid access ID and, optionally, a different write ID.", nameof(definition));
        }
        if (!_accessAreas.TryAdd(definition.Id, definition) && _accessAreas[definition.Id] != definition)
        {
            throw new ArgumentException("The access ID already has another definition.", nameof(definition));
        }
    }

    public AccountAccessDefinition? Area(string id) => _accessAreas.GetValueOrDefault(id);

    public ConnectedAccountAccess IncludingReads(ConnectedAccountAccess access) =>
        new(access.Ids.Concat(_accessAreas.Values
            .Where(area => area.WriteId is { } write && access.Contains(write))
            .Select(area => area.Id)));

    public void SetNormalizer(string provider, Func<string, string> normalize) => _normalizers[provider] = normalize;

    public string Normalize(string provider, string scope) =>
        _normalizers.TryGetValue(provider, out var normalize) ? normalize(scope) : scope;

    public void Add(string provider, string access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features,
        bool includesWriteAccess = false)
    {
        if (scopes.Count == 0)
        {
            throw new ArgumentException("Register at least one OAuth scope.", nameof(scopes));
        }
        AddRequest(provider, access, scopes, features, includesWriteAccess);
    }

    internal void AddCredentialAccess(string provider, string access, IReadOnlyList<Type> features, bool includesWriteAccess,
        bool grantOnly = false) =>
        AddRequest(provider, access, [], features, includesWriteAccess, grantOnly);

    private void AddRequest(string provider, string access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features,
        bool includesWriteAccess, bool grantOnly = false)
    {
        if (!AccountAccessDefinition.IsValidId(access) || features.Count == 0)
        {
            throw new ArgumentException("Register one access area with at least one feature.", nameof(access));
        }
        _requests.Add(new(provider, access, [.. scopes], [.. features], includesWriteAccess) { GrantOnly = grantOnly });
    }
}
