using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Jobs;

/// <summary>
/// The Jobs module's owner link: creates the user's job queue, work items, job state and job logs. Read them with
/// <c>user.Jobs</c>, <c>user.JobStates</c> and <c>user.JobLogs</c>.
/// </summary>
internal sealed class UserJobsLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        Func<IEnumerable<IJobAdmissionPolicy>> policies = services.GetServices<IJobAdmissionPolicy>;
        var queue = ActivatorUtilities.CreateInstance<JobQueue>(services, user, policies);
        user.Features.Set<IJobQueue>(queue);
        user.Features.Set<IAgentOrchestratorService>(ActivatorUtilities.CreateInstance<AgentOrchestrator>(services, user, queue));
        user.Features.Set<IJobStateStore>(ActivatorUtilities.CreateInstance<UserJobStateStore>(services, user));
        user.Features.Set<IJobLogReader>(new JobLogReader(queue, services.GetRequiredService<JobLogStore>));
        return next();
    }
}

internal static class UserJobsExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's job queue, under the work items <c>user.Jobs</c> exposes.</summary>
        internal IJobQueue JobQueue => user.Features.Get<IJobQueue>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with jobs.");
    }
}

internal static class UserJobsRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds the Jobs owner link to the user chain, with the shared registrations that forward to the scope's user for
        /// consumers that still take the work items, job queue or job logs from DI.
        /// </summary>
        internal ITayOsBuilder AddUserJobs()
        {
            var services = tayOs.Builder.Services;
            services.TryAddScoped<IAgentOrchestratorService, ScopedUserJobs>();
            services.TryAddScoped<IJobLogReader, ScopedUserJobs>();
            services.TryAddScoped<IJobQueue>(provider => provider.GetRequiredService<ITayOsUser>().JobQueue);
            return tayOs.AddFeatureProvider<IUserFeatureContext, UserJobsLink>();
        }
    }
}

/// <summary>
/// The scope's user's work items and job logs, for consumers that still take them from DI. It reads the scope's user only
/// when called, so a component or service created before its scope's user is opened can still be constructed.
/// </summary>
internal sealed class ScopedUserJobs(IServiceProvider services) : IAgentOrchestratorService, IJobLogReader
{
    private ITayOsUser User => services.GetRequiredService<ITayOsUser>();

    public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default) =>
        User.Jobs.QueueAsync(request, cancellationToken);

    public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
        User.Jobs.GetAllAsync(cancellationToken);

    public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
        User.Jobs.GetByIdAsync(workItemId, cancellationToken);

    public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
        User.Jobs.CancelAsync(workItemId, cancellationToken);

    public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
        User.Jobs.RetryAsync(workItemId, cancellationToken);

    public Task<IReadOnlyList<JobLogEntry>> ReadAsync(string jobId, CancellationToken ct) => User.JobLogs.ReadAsync(jobId, ct);
}
