using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Jobs;

namespace TayOs.Services;

/// <summary>The platform services every Taylor OS host needs, whichever providers and modules it adds.</summary>
internal static class PlatformRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers time, user scopes, the shared cache, AI, jobs, account binding, private account images and
        /// user features.
        /// </summary>
        public ITayOsBuilder AddPlatform()
        {
            var builder = tayOs.Builder;
            var services = builder.Services;
            if (services.Any(d => d.ServiceType == typeof(PlatformMarker)))
            {
                return tayOs;
            }

            services.AddSingleton<PlatformMarker>();
            // Services read the current time through TimeProvider so tests can control it.
            services.TryAddSingleton(TimeProvider.System);
            services.AddTaylorOsExecutionScopes();
            builder.AddSharedCache();
            services.AddOwnerChanges();
            tayOs.AddAccountFeatures().AddAccountBindingClients();
            tayOs.AddAI().AddConnectedAccountState().AddJobs().AddAccountImages();
            return tayOs.AddUserFeatures();
        }
    }

    private sealed class PlatformMarker;
}
