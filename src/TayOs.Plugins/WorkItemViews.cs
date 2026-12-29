using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;

namespace TayOs.Plugins;

/// <summary>
/// Names where a job's owner shows some of its jobs, so summaries such as Today open the job there instead of Queue. The
/// platform adds the first view a source returns to <see cref="WorkItemProgress.View"/>.
/// </summary>
public interface IWorkItemViewSource
{
    /// <summary>Where <paramref name="progress"/> is shown, or null when this source doesn't own its kind.</summary>
    WorkItemView? Find(WorkItemProgress progress);
}

public static class WorkItemViewExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers a singleton source of job views. Adding it again has no effect.</summary>
        public ITayOsBuilder AddWorkItemViews<TSource>()
            where TSource : class, IWorkItemViewSource
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IWorkItemViewSource, TSource>());
            return builder;
        }
    }
}
