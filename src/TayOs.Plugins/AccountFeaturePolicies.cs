using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Lets a module allow or deny an account feature from its own state, such as a setting the owner turned off. Binding
/// consults every policy after the provider binds the account's features, and a feature any policy denies isn't bound,
/// so <c>Features.Get&lt;T&gt;()</c> returns null and the scheduler and panes treat the account as not having it.
/// </summary>
/// <remarks>Policies run in the account owner's scope. A denial isn't an authorization check: writes still check the grant
/// when they commit.</remarks>
public interface IAccountFeaturePolicy
{
    /// <summary>Whether <paramref name="grant"/>'s account may have <paramref name="feature"/>. Allow features you don't govern.</summary>
    ValueTask<bool> AllowsAsync(AccountGrant grant, Type feature, CancellationToken ct);
}

public static class AccountFeaturePolicyExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Adds <typeparamref name="TPolicy"/> to the policies account binding consults. Adding it again has no effect.</summary>
        public ITayOsBuilder AddAccountFeaturePolicy<TPolicy>() where TPolicy : class, IAccountFeaturePolicy
        {
            tayOs.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountFeaturePolicy, TPolicy>());
            return tayOs;
        }
    }
}
