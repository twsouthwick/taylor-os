using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

internal static class TasksPaneInputs
{
    internal static IServiceCollection AddTasksPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ImplementationInstance is JobRegistration job &&
                job.Kind == TaskJobKinds.Refresh))
            return services;
        return services.AddPaneView<TasksPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            TasksPaneSource.Attach(context.Host, context.Services);
        }
    }

    private sealed class TasksPaneSource(ITaskSnapshots snapshots, IConnectedAccountAccessGaps gaps) : ITasksPaneInputs
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserTasks>() is { } tasks)
                user.Features.Set<ITasksPaneInputs>(new TasksPaneSource(tasks.Snapshots,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public async Task<TasksPaneData> ReadAsync(CancellationToken ct)
        {
            var sources = await snapshots.ReadAsync(ct);
            var missing = await gaps.ReadMissingAsync(ConnectedAccountAccess.TasksRead, ct);
            return new(sources, missing.Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access)).ToArray());
        }
    }
}
