using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>Registers the platform's owner-scoped dashboard preferences, page layouts and custom pages.</summary>
public static class UserPagesRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds <c>user.Design</c>, the user's display preferences, <c>user.PageLayouts</c> and <c>user.Pages</c> to the user
        /// chain. A registered <see cref="IDashboardPreferenceStore"/> or <see cref="IUserPageStore"/> replaces the database
        /// store.
        /// </summary>
        public ITayOsBuilder AddUserPages()
        {
            var services = tayOs.Builder.Services;
            services.TryAddSingleton<IDashboardPreferenceStore, DashboardPreferenceDbStore>();
            services.TryAddSingleton<IUserPageStore, UserPageDbStore>();
            return tayOs.AddFeatureProvider<IUserFeatureContext, UserDesignLink>()
                .AddFeatureProvider<IUserFeatureContext, UserPageLayoutsLink>()
                .AddFeatureProvider<IUserFeatureContext, UserPagesLink>();
        }
    }
}
