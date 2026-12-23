using TayOs.Accounts;

namespace TayOs.Plugins;

public sealed record ConnectedAccountScopeRequest(
    string Provider, ConnectedAccountAccess Access, IReadOnlyList<string> Scopes, IReadOnlyList<Type> Features);

public sealed class ConnectedAccountScopeOptions
{
    private readonly List<ConnectedAccountScopeRequest> _requests = [];
    private readonly HashSet<ConnectedAccountAccess> _accessAreas = [];
    private readonly Dictionary<string, Func<string, string>> _normalizers = new(StringComparer.Ordinal);

    public IReadOnlyList<ConnectedAccountScopeRequest> Requests => _requests;

    /// <summary>Registers an additional single-bit area in the persisted access mask.</summary>
    public void RegisterAccessArea(ConnectedAccountAccess access)
    {
        if (!IsSingleBit(access))
        {
            throw new ArgumentException("Register exactly one access bit.", nameof(access));
        }
        _accessAreas.Add(access);
    }

    public void SetNormalizer(string provider, Func<string, string> normalize) => _normalizers[provider] = normalize;

    public string Normalize(string provider, string scope) =>
        _normalizers.TryGetValue(provider, out var normalize) ? normalize(scope) : scope;

    public void Add(string provider, ConnectedAccountAccess access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features)
    {
        if (!IsSingleBit(access) || !(Enum.IsDefined(access) || _accessAreas.Contains(access))
            || scopes.Count == 0 || features.Count == 0)
        {
            throw new ArgumentException("Register one access area with at least one scope and feature.", nameof(access));
        }
        _requests.Add(new(provider, access, [.. scopes], [.. features]));
    }

    private static bool IsSingleBit(ConnectedAccountAccess access) =>
        System.Numerics.BitOperations.IsPow2((int)access);
}
