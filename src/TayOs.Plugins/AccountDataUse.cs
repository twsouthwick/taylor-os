using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>The data-use policy each provider kind declared with <c>AddAccountDataUse</c>.</summary>
public sealed class AccountDataUseOptions
{
    private readonly Dictionary<string, AccountDataUse> _policies = new(StringComparer.Ordinal);

    /// <summary>The policy declared for <paramref name="providerKind"/>, or <see cref="AccountDataUse.Unrestricted"/>.</summary>
    public AccountDataUse For(string providerKind) =>
        _policies.TryGetValue(providerKind, out var policy) ? policy : AccountDataUse.Unrestricted;

    internal void Add(string providerKind, AccountDataUse policy)
    {
        if (_policies.TryGetValue(providerKind, out var existing) && existing != policy)
            throw new InvalidOperationException($"Account provider '{providerKind}' declares more than one data-use policy.");
        _policies[providerKind] = policy;
    }
}

public static class AccountDataUseRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Declares whether data from <paramref name="providerKind"/> accounts may reach the model and how long cached copies
        /// may be kept. The host binds it on each of the kind's accounts after every provider link, so links can't change it.
        /// </summary>
        public ITayOsBuilder AddAccountDataUse(string providerKind, AccountDataUse policy)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerKind);
            ArgumentNullException.ThrowIfNull(policy);
            tayOs.Builder.Services.Configure<AccountDataUseOptions>(options => options.Add(providerKind, policy));
            tayOs.AddFeaturePolicy<IAccountFeatureContext, AccountDataUseLink>();
            return tayOs;
        }
    }
}

internal sealed class AccountDataUseLink(IOptions<AccountDataUseOptions> options) : IFeatureProvider<IAccountFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        await next();
        var features = context.Host.Features;
        features[typeof(AccountDataUse)] = null;
        if (options.Value.For(context.Host.Provider.Id) is var policy && policy != AccountDataUse.Unrestricted)
            features.Set(policy);
    }
}
