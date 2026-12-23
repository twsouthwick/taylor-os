using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// Agent-readable feeds kept in memory per owner, for agent-run tests whose subject isn't News. The module's own tests
/// cover which saved entries it exposes.
/// </summary>
internal static class TestNewsFeeds
{
    private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, (NewsAgentFeed Feed, NewsAgentExcerpt[] Excerpts)>> Feeds = new();

    internal static Guid Add(Guid owner, string title, params NewsAgentExcerpt[] excerpts)
    {
        var id = Guid.NewGuid();
        Feeds.GetOrAdd(owner, _ => new())[id] = (new(id, title), excerpts);
        return id;
    }

    internal static IServiceCollection AddTestNewsFeeds(this IServiceCollection services) =>
        services.AddScoped<INewsAgentFeeds>(sp => new OwnerFeeds(sp.GetRequiredService<ICurrentUser>().User.Id));

    private sealed class OwnerFeeds(Guid owner) : INewsAgentFeeds
    {
        private IReadOnlyDictionary<Guid, (NewsAgentFeed Feed, NewsAgentExcerpt[] Excerpts)> Mine =>
            Feeds.TryGetValue(owner, out var feeds) ? feeds : new Dictionary<Guid, (NewsAgentFeed, NewsAgentExcerpt[])>();

        public Task<IReadOnlyList<NewsAgentFeed>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsAgentFeed>>([.. Mine.Values.Select(feed => feed.Feed).OrderBy(feed => feed.Title)]);

        public Task<Guid?> ReadRevisionAsync(Guid feed, CancellationToken ct) =>
            Task.FromResult<Guid?>(Mine.ContainsKey(feed) ? feed : null);

        public Task<IReadOnlyList<NewsAgentExcerpt>> ReadExcerptsAsync(Guid feed, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsAgentExcerpt>>(Mine.TryGetValue(feed, out var found) ? [.. found.Excerpts.Take(limit)] : []);
    }
}
