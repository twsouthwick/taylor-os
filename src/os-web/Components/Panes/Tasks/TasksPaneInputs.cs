using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

internal static class TasksPaneInputs
{
    internal static IServiceCollection AddTasksPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(ITaskSnapshots)))
            return services;
        services.TryAddScoped<ITasksPaneInputs, TasksPaneSource>();
        return services.AddConnectedAccountAccessGaps().AddPaneView<TasksPaneView>();
    }

    private sealed class TasksPaneSource(ITaskSnapshots snapshots, IConnectedAccountAccessGaps gaps) : ITasksPaneInputs
    {
        public async Task<TasksPaneData> ReadAsync(CancellationToken ct)
        {
            var sources = await snapshots.ReadAsync(ct);
            var missing = await gaps.ReadMissingAsync(ConnectedAccountAccess.TasksRead, ct);
            return new(sources, missing.Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access)).ToArray());
        }
    }
}
