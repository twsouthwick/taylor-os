using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>The selected account and the grant revision approved for this tool's feature.</summary>
public sealed record AgentAccountResource<TFeature>(string Alias, Guid Revision) : AgentToolResource, IAccountSourceResource
    where TFeature : class
{
    string IAccountSourceResource.AccountAlias => Alias;
}

public static class AccountAgentToolScopeExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>Registers the account picker and access checks for tools that read <typeparamref name="TFeature"/>.</summary>
        public void SetAccountAgentToolScope<TFeature>(string toolLabel, string scopeLabel, string missing) where TFeature : class
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(toolLabel);
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeLabel);
            ArgumentException.ThrowIfNullOrWhiteSpace(missing);
            user.SetAgentToolScope<AgentAccountResource<TFeature>>(() => new AccountAgentToolScope<TFeature>(user, toolLabel, scopeLabel, missing));
        }
    }

    extension<TFeature>(AgentToolContext<AgentAccountResource<TFeature>> context) where TFeature : class
    {
        /// <summary>Reads the feature on the approved grant only, releasing the bound account after the read.</summary>
        public async Task<TResult> ReadAccountFeatureAsync<TResult>(Func<TFeature, CancellationToken, Task<TResult>> read,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(read);
            var (user, resource) = context;
            IConnectedAccount? account = null;
            try
            {
                var (bound, status) = await user.BindAccountAsync(resource.Alias, resource.Revision, ct);
                account = bound;
                if (status != AccountGrantBindingStatus.Bound || account?.Alias != resource.Alias
                    || !account.DataUse.AllowsSelectedUse || account.Features.Get<TFeature>() is not { } feature)
                {
                    throw new AgentToolAccessException();
                }
                ct.ThrowIfCancellationRequested();
                return await read(feature, ct);
            }
            catch (ProviderDisabledException)
            {
                throw new AgentToolAccessException();
            }
            catch (AccountProviderException exception) when (exception.Failure is AccountProviderFailure.ReconnectRequired
                or AccountProviderFailure.ConnectionChanged or AccountProviderFailure.NotFound)
            {
                throw new AgentToolAccessException();
            }
            finally
            {
                if (account is not null)
                    await FeatureHostLifetime.ReleaseAsync(account);
            }
        }
    }
}

internal sealed class AccountAgentToolScope<TFeature>(ITayOsUser user, string toolLabel, string scopeLabel, string missing)
    : AgentToolScopeProvider<AgentAccountResource<TFeature>> where TFeature : class
{
    public override string ToolLabel => toolLabel;
    public override string ScopeLabel => scopeLabel;
    public override string Missing => missing;
    public override string AccessChangedGuidance => $"{ToolLabel}: {Missing}";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct)
    {
        var choices = new List<AgentToolScopeOption>();
        foreach (var account in await user.ReadAccountsAsync(ct))
        {
            if (account.DataUse.AllowsSelectedUse && account.Features.Get<TFeature>() is not null
                && await ResolveAsync(user.Id, account.Alias, ct) is not null)
                choices.Add(new(account.Alias, account.DisplayName));
        }
        return choices;
    }

    public override async Task<AgentToolResourceGrant<AgentAccountResource<TFeature>>?> ResolveAsync(Guid ownerId, string alias,
        CancellationToken ct) =>
        ownerId != Guid.Empty && ownerId == user.Id
            && await user.ReadAccountRevisionAsync<TFeature>(alias, ct) is { } revision && revision != Guid.Empty
            ? new(new(alias, revision), revision)
            : null;

    public override string Describe(AgentAccountResource<TFeature> resource) => $"{ScopeLabel}: {resource.Alias}";
}
