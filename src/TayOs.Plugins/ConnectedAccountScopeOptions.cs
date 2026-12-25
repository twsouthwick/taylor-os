using TayOs.Accounts;

namespace TayOs.Plugins;

public sealed record ConnectedAccountScopeRequest(
    string Provider, ConnectedAccountAccess Access, IReadOnlyList<string> Scopes, IReadOnlyList<Type> Features);

public sealed class ConnectedAccountScopeOptions
{
    private readonly List<ConnectedAccountScopeRequest> _requests = [];
    private readonly Dictionary<ConnectedAccountAccess, string> _accessAreas = [];
    private readonly Dictionary<string, Func<string, string>> _normalizers = new(StringComparer.Ordinal);

    public IReadOnlyList<ConnectedAccountScopeRequest> Requests => _requests;

    /// <summary>Registers an additional single-bit area in the persisted access mask.</summary>
    public void RegisterAccessArea(ConnectedAccountAccess access, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (!IsSingleBit(access) || Enum.IsDefined(access))
        {
            throw new ArgumentException("Register one new access bit.", nameof(access));
        }
        if (!_accessAreas.TryAdd(access, label) && _accessAreas[access] != label)
        {
            throw new ArgumentException("The access bit is already registered with another label.", nameof(access));
        }
    }

    public string? AccessAreaLabel(ConnectedAccountAccess access) => _accessAreas.GetValueOrDefault(access);

    public void SetNormalizer(string provider, Func<string, string> normalize) => _normalizers[provider] = normalize;

    public string Normalize(string provider, string scope) =>
        _normalizers.TryGetValue(provider, out var normalize) ? normalize(scope) : scope;

    public void Add(string provider, ConnectedAccountAccess access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features)
    {
        if (scopes.Count == 0)
        {
            throw new ArgumentException("Register at least one OAuth scope.", nameof(scopes));
        }
        AddRequest(provider, access, scopes, features);
    }

    internal void AddCredentialAccess(string provider, ConnectedAccountAccess access, IReadOnlyList<Type> features) =>
        AddRequest(provider, access, [], features);

    private void AddRequest(string provider, ConnectedAccountAccess access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features)
    {
        if (!IsSingleBit(access) || !(Enum.IsDefined(access) || _accessAreas.ContainsKey(access)) || features.Count == 0)
        {
            throw new ArgumentException("Register one access area with at least one feature.", nameof(access));
        }
        _requests.Add(new(provider, access, [.. scopes], [.. features]));
    }

    private static bool IsSingleBit(ConnectedAccountAccess access) =>
        System.Numerics.BitOperations.IsPow2((int)access);
}
