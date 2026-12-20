using TayOs.Components.Panes.News;

namespace TayOs.Tests.Fakes;

internal sealed class UnexpectedNewsDigestStart : INewsDigestRuns
{
    public Task<NewsDigestStart> StartAsync(CancellationToken ct) =>
        throw new InvalidOperationException("This test should not start a News digest run.");
}
