using TayOs.Accounts;

namespace TayOs.Plugins;

public sealed record ConnectedAccountScopeRequest(
    string Provider, ConnectedAccountAccess Access, IReadOnlyList<string> Scopes, IReadOnlyList<Type> Features);

public sealed class ConnectedAccountScopeOptions
{
    private readonly List<ConnectedAccountScopeRequest> _requests = [];

    public IReadOnlyList<ConnectedAccountScopeRequest> Requests => _requests;

    public void Add(string provider, ConnectedAccountAccess access, IReadOnlyList<string> scopes, IReadOnlyList<Type> features)
    {
        if (access is not (ConnectedAccountAccess.MailRead or ConnectedAccountAccess.MailWrite
            or ConnectedAccountAccess.CalendarRead or ConnectedAccountAccess.CalendarWrite) || scopes.Count == 0 || features.Count == 0)
        {
            throw new ArgumentException("Register one access area with at least one scope and feature.", nameof(access));
        }
        _requests.Add(new(provider, access, [.. scopes], [.. features]));
    }
}
