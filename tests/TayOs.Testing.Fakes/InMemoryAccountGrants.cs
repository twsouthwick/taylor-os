using TayOs.Data;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>One owner's revision fence over test-supplied accounts. A null account represents an unavailable provider.</summary>
public sealed class InMemoryAccountGrants : IUserAccountGrants
{
    private readonly Dictionary<string, (Guid Revision, IConnectedAccount? Account)> _grants = new(StringComparer.Ordinal);

    public void Set(string alias, Guid revision, IConnectedAccount? account)
    {
        if (account is not null && account.Alias != alias)
            throw new ArgumentException("The bound account's alias must match the grant.", nameof(account));
        _grants[alias] = (revision, account);
    }

    public bool Remove(string alias) => _grants.Remove(alias);

    public Task<Guid?> ReadRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<Guid?>(_grants.TryGetValue(alias, out var grant) &&
            grant.Account?.Features.Get<TFeature>() is not null ? grant.Revision : null);
    }

    public Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(string alias, Guid revision,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        (IConnectedAccount?, AccountGrantBindingStatus) result =
            !_grants.TryGetValue(alias, out var grant) ? (null, AccountGrantBindingStatus.GrantMissing) :
            grant.Revision != revision ? (null, AccountGrantBindingStatus.RevisionChanged) :
            grant.Account is null ? (null, AccountGrantBindingStatus.ProviderUnavailable) :
            (grant.Account, AccountGrantBindingStatus.Bound);
        return Task.FromResult(result);
    }
}
