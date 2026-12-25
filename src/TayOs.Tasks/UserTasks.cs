using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

/// <summary>Creates the user's Tasks stores, bound to that user, and sets them as <c>user.Tasks</c>.</summary>
internal sealed class TasksUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var store = ActivatorUtilities.CreateInstance<TaskStore>(context.Services, context.Host);
        context.Host.Features.Set<IUserTasks>(new UserTasks(store,
            ActivatorUtilities.CreateInstance<TaskSnapshots>(context.Services, store),
            ActivatorUtilities.CreateInstance<TaskMutations>(context.Services, store)));
        return next();
    }
}

internal sealed class UserTasks(TaskStore store, TaskSnapshots snapshots, TaskMutations writes) : IUserTasks
{
    internal TaskStore Store => store;
    internal TaskMutations Writes => writes;

    public ITaskSnapshots Snapshots => snapshots;
    public ITaskMutations Mutations => writes;

    internal static UserTasks Of(ITayOsUser user) => user.Tasks as UserTasks
        ?? throw new InvalidOperationException("The user's Tasks stores weren't added by the Tasks module.");
}
