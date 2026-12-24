using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

public static class TasksModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTasks()
        {
            builder.AddDbModelPlugin<TaskModel>()
                .AddTodayPaperContributor<TasksPaperContributor>()
                .AddJob<DashboardJobPayload, TaskRefresh>(TaskJobKinds.Refresh, replaySafe: true,
                    coalescing: JobCoalescing.SameKindAndConnection, connection: JobConnection.Required,
                    createPayload: _ => new("Tasks", "Refresh tasks", null), recordCopilotSessions: false)
                .AddJob<DashboardJobPayload, TaskWriteJob>(TaskJobKinds.Write, connection: JobConnection.Required,
                    requestInputType: typeof(TaskWriteRequest), recordCopilotSessions: false);
            builder.Builder.Services.TryAddScoped<TaskStore>();
            builder.Builder.Services.TryAddScoped<ITaskSnapshots, TaskSnapshots>();
            builder.Builder.Services.TryAddScoped<TaskMutations>();
            builder.Builder.Services.TryAddScoped<ITaskMutations>(services => services.GetRequiredService<TaskMutations>());
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TaskRefreshAdmission>());
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TaskWriteAdmission>());
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountReconnectObserver, TaskReconnectObserver>());
            return builder;
        }
    }
}
