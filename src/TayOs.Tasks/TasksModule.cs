using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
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
            builder.AddAccountAccessArea(new(TasksAccountAccess.ReadId, "Read tasks", "See tasks without changing them.")
                    { GroupLabel = "Tasks", WriteId = TasksAccountAccess.WriteId, SelectedByDefault = false })
                .AddAccountAccessArea(new(TasksAccountAccess.WriteId, "Change tasks",
                    "See tasks and create, edit, complete or reopen them.")
                    { ChoiceLabel = "Read and change", SummaryLabel = "read and change", SelectedByDefault = false })
                .AddDbModelPlugin<TaskModel>()
                .AddAccountDataRetention<TaskRetention>()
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
