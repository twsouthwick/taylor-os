using TayOs.Models;

namespace TayOs.Components.Panes.News;

public interface INewsDigestRuns
{
    Task<NewsDigestStart> StartAsync(CancellationToken ct);
}

public sealed record NewsDigestStart(WorkItemProgress? Job, string? Error);
