using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Plugins;

namespace TayOs.Jobs;

public static class JobsModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers the job engine, job-owned schema, orchestrator and worker.</summary>
        public ITayOsBuilder AddJobs()
        {
            var services = builder.Builder.Services;
            if (services.Any(descriptor => descriptor.ServiceType == typeof(JobsMarker)))
            {
                return builder;
            }

            services.AddSingleton<JobsMarker>();
            builder.AddJobsModel();
            services.AddOptions<JobRunnerOptions>()
                .BindConfiguration("JobRunner")
                .Validate(options => options.MaxConcurrency > 0 && options.MaxAttempts > 0
                    && options.PollInterval >= TimeSpan.FromMilliseconds(10)
                    && options.LeaseDuration >= options.PollInterval * 3 && options.RetryDelay > TimeSpan.Zero,
                    "Jobs require positive concurrency, attempts and retry delay, a poll interval of at least 10 ms and a lease at least three times that interval.")
                .ValidateOnStart();
            // The worker resolves each job's user in its owner scope, so a host without one must not start claiming jobs.
            services.AddOptions<JobUserRegistration>()
                .Validate<IServiceProviderIsService>((_, registered) => registered.IsService(typeof(ITayOsUser)),
                    "Jobs run as their owner's ITayOsUser. Register the user features before starting the job worker.")
                .ValidateOnStart();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<JobSignals>();
            services.TryAddSingleton<ProtectedJobData>();
            services.TryAddScoped<JobQueue>();
            services.TryAddScoped<IJobQueue>(provider => provider.GetRequiredService<JobQueue>());
            services.TryAddScoped<IAgentOrchestratorService, AgentOrchestrator>();
            services.TryAddScoped<IJobHandler<DashboardJobPayload>, SyntheticDashboardJobHandler>();
            builder.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(JobKind.AnalyzeDashboard, replaySafe: true,
                connection: JobConnection.Optional);
            services.TryAddScoped<JobLogStore>();
            services.TryAddScoped<IJobLogReader>(provider => provider.GetRequiredService<JobLogStore>());
            services.AddJobSystemStore();
            builder.AddJobStateStore();
            builder.AddUserPresence<OwnerJobs, OwnerJobsLink>();
            services.AddHostedService<JobWorker>();
            services.AddAccountSyncScheduler();
            return builder;
        }
    }

    private sealed class JobsMarker;

    private sealed class JobUserRegistration;
}
