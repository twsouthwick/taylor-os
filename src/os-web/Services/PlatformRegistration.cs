using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Services.AgentRuns;

namespace TayOs.Services;

/// <summary>The platform services every Taylor OS host needs, whichever providers and modules it adds.</summary>
internal static class PlatformRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers time, user scopes, PostgreSQL and its migrator, the shared cache, Copilot, jobs, account binding and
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
            // Also registers DatabaseMigrator ahead of every hosted service, so the schema is current before any of them start.
            services.AddTaylorOsPostgres(builder.Configuration, builder.Environment.IsDevelopment());
            services.AddDatabaseHealthCheck();
            builder.AddSharedCache();
            services.AddOwnerChanges();
            services.AddHtmlToText();
            services.AddConnectedAccountResolver();
            services.AddCopilotAgents();
            services.AddTayOsEmbeddings(builder.Configuration);
            tayOs.AddSystemDbContextFactory().AddConnectedAccountState().AddJobs().AddAgentRuns()
                .AddAgentReadTools().AddDailyBriefing();
            services.AddDatabaseRetention();
            return tayOs.AddUserFeatures();
        }
    }

    private sealed class PlatformMarker;
}
