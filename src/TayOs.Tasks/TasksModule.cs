using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

public static class TasksModule
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTasks()
        {
            builder.Builder.Services.AddOptions<ConnectedAccountScopeOptions>();
            builder.AddDbModelPlugin<TaskModel>()
                .AddTodayAccountSource<ITaskReadFeature>()
                .AddTodayPaperContributor<TasksPaperContributor>()
                .AddJob<DashboardJobPayload, TaskRefresh>(TaskJobKinds.Refresh, replaySafe: true,
                    coalescing: JobCoalescing.SameKindAndConnection, connection: JobConnection.Required,
                    createPayload: _ => new("Tasks", "Refresh tasks", null), recordCopilotSessions: false)
                .AddAccountSync<ITaskReadFeature>(TaskJobKinds.Refresh, RefreshInterval, "Tasks", "Scheduled Tasks refresh")
                .AddJob<DashboardJobPayload, TaskWriteJob>(TaskJobKinds.Write, connection: JobConnection.Required,
                    requestInputType: typeof(TaskWriteRequest), recordCopilotSessions: false)
                .AddFeatureProvider<IUserFeatureContext, TasksUserLink>();
            builder.Builder.Services.TryAddSingleton<Func<ITayOsUser, ITaskMutationStore>>(services =>
                user => ActivatorUtilities.CreateInstance<TaskStore>(services, user));
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TaskRefreshAdmission>());
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TaskWriteAdmission>());
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountReconnectObserver, TaskReconnectObserver>());
            return builder;
        }
    }
}
