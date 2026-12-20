using TayOs.Accounts;

namespace TayOs.Plugins;

public enum ConnectedAccountScopeUse
{
    /// <summary>Ordinary connect and reconnect fail unless these scopes are granted.</summary>
    Required,
    /// <summary>Ordinary consent requests these scopes, but the affected capability may be declined.</summary>
    Optional,
    /// <summary>Only the explicit enable-cleanup flow requests these scopes.</summary>
    Cleanup,
}

public sealed record ConnectedAccountScopeRequest(
    string Provider, ConnectedAccountCapabilities Capability, ConnectedAccountScopeUse Use, IReadOnlyList<string> Scopes,
    Type? Feature = null);

public sealed class ConnectedAccountScopeOptions
{
    private readonly List<ConnectedAccountScopeRequest> _requests = [];

    public IReadOnlyList<ConnectedAccountScopeRequest> Requests => _requests;

    public void Add(string provider, ConnectedAccountCapabilities capability, ConnectedAccountScopeUse use,
        Type? feature, IReadOnlyList<string> scopes)
    {
        if (capability is not (ConnectedAccountCapabilities.Mail or ConnectedAccountCapabilities.Calendar) || scopes.Count == 0)
        {
            throw new ArgumentException("Register one capability with at least one scope.", nameof(scopes));
        }
        _requests.Add(new(provider, capability, use, [.. scopes], feature));
    }
}
