using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Home;

public static class HomeModule
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    internal const string ScheduledTitle = "Scheduled Home refresh";
    internal const string ManualTitle = "Refresh home devices";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds the Home read area and each owner's entity allowlist in the <c>home</c> schema, as <c>user.Home</c>. A
        /// provider binds <see cref="IHomeEntityCatalog"/> and <see cref="IHomeStateReader"/> on accounts with Home read
        /// access; allowlisted entities are refreshed every five minutes and on request, keeping only the latest reading.
        /// </summary>
        public ITayOsBuilder AddHome()
        {
            tayOs.AddAccountAccessArea(new(HomeAccountAccess.ReadId, "Read home status",
                    "See the status of home devices you select, without controlling them.")
                {
                    SelectedByDefault = false
                })
                .AddDbModelPlugin<HomeModel>()
                .AddJob<DashboardJobPayload, HomeRefresh>(HomeJobKinds.Refresh, replaySafe: true,
                    coalescing: JobCoalescing.SameKindAndConnection, connection: JobConnection.Required,
                    // The scheduler's title marks a scheduled refresh; any other request is the owner's Refresh.
                    createPayload: request => new("Home", request.Title == ScheduledTitle ? ScheduledTitle : ManualTitle, null),
                    recordCopilotSessions: false)
                .AddAccountSync<IHomeStateReader>(HomeJobKinds.Refresh, RefreshInterval, "Home", ScheduledTitle)
                .AddFeatureProvider<IUserFeatureContext, HomeUserLink>();
            var services = tayOs.Builder.Services;
            services.TryAddSingleton<Func<ITayOsUser, IHomeEntityStore>>(provider =>
                user => ActivatorUtilities.CreateInstance<HomeEntityStore>(provider, user));
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, HomeRefreshAdmission>());
            return tayOs;
        }
    }
}
