using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.Test;

internal sealed class TestTasksLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<TestAccountBinding>() is { } binding)
            context.Bind<ITaskReadFeature>(() => new TestTasks(binding.User));
        return next();
    }
}

internal sealed class TestTasks(ITayOsUser user) : ITaskReadFeature
{
    private static readonly TaskListKey List = new(TestAccounts.Alias, "sample-tasks");

    public bool CanArchive => false;

    public async Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        return [new(List, "Sample Tasks")];
    }

    public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        if (list != List)
            throw new AccountProviderException(AccountProviderFailure.NotFound);

        return
        [
            new(new(List, "review-notes"), new("Review the sample notes", "An open task with a date-only deadline.",
                new TaskDue(new DateDue(new DateOnly(2026, 6, 15)))), false, "1"),
            new(new(List, "plan-demo"), new("Plan a sample demo", "An open task with a timed deadline.",
                new TaskDue(new TimedDue(new DateTimeOffset(2026, 6, 17, 15, 0, 0, TimeSpan.Zero)))), false, "1"),
            new(new(List, "explore-dashboard"), new("Explore the sample dashboard", null, null), true, "1")
        ];
    }

    private async Task RequireAvailableAsync(CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(TestAccounts.Provider, ct);
        await using var db = await user.Data.CreateDbContextAsync(ct);
        if (!await TestAccounts.Query(db).AnyAsync(account => ConnectedAccountState.HasAccess(account.AccessIds, TasksAccountAccess.ReadId), ct))
            throw new AccountProviderException(AccountProviderFailure.NotFound);
    }
}
