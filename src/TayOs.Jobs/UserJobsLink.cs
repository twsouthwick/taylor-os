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
        var orchestrator = ActivatorUtilities.CreateInstance<AgentOrchestrator>(services, user, queue);
        user.Features.Set<IAgentOrchestratorService>(orchestrator);
        user.Features.Set<Services.IJobQueue>(orchestrator);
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
        /// <summary>Adds the Jobs owner link to the user chain.</summary>
        internal ITayOsBuilder AddUserJobs() => tayOs.AddFeatureProvider<IUserFeatureContext, UserJobsLink>();
    }
}
