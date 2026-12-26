using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Plugins;

public static class TodaySourceRequirementExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTodaySourceRequirement<T>() where T : class, ITodaySourceRequirement
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITodaySourceRequirement, T>());
            return builder;
        }

        public ITayOsBuilder AddTodayAccountSource<TFeature>() where TFeature : class =>
            builder.AddTodaySourceRequirement<AccountSource<TFeature>>();
    }

    private sealed class AccountSource<TFeature> : ITodaySourceRequirement where TFeature : class
    {
        // Only currently bound accounts participate; unavailable or disabled accounts don't expose capabilities.
        public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
            (await user.ReadAccountsAsync(ct)).Any(account => account.Features.Get<TFeature>() is not null);
    }
}
