using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

/// <summary>Creates the user's Tasks stores, bound to that user, and sets them as <c>user.Tasks</c>.</summary>
internal sealed class TasksUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
        var store = services.GetService<ITaskMutationStore>() ?? services.GetRequiredService<Func<ITayOsUser, ITaskMutationStore>>()(user);
        user.Features.Set<IUserTasks>(new UserTasks(store,
            ActivatorUtilities.CreateInstance<TaskSnapshots>(services, user, store),
            ActivatorUtilities.CreateInstance<TaskMutations>(services, user, store)));
        return next();
    }
}

internal sealed class UserTasks(ITaskMutationStore store, TaskSnapshots snapshots, TaskMutations writes) : IUserTasks
{
    internal ITaskMutationStore Store => store;
    internal TaskMutations Writes => writes;

    public ITaskSnapshots Snapshots => snapshots;
    public ITaskMutations Mutations => writes;

    internal static UserTasks Of(ITayOsUser user) => user.Tasks as UserTasks
        ?? throw new InvalidOperationException("The user's Tasks stores weren't added by the Tasks module.");
}
