namespace TayOs.News;

internal sealed class NewsAgentScope(NewsSubscriptionStore news, ITayOsUser user) : AgentToolScopeProvider<AgentFeedResource>
{
    public override string ToolLabel => "News";
    public override string ScopeLabel => "Public feed";
    public override string Missing => "Add or resume a public feed in News, then refresh it.";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct) =>
        [.. (await news.ListModelFeedsAsync(ct)).Select(feed => new AgentToolScopeOption(feed.Id.ToString(), feed.Title))];

    public override async Task<AgentToolResourceGrant<AgentFeedResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct) =>
        ownerId == user.Id && Guid.TryParse(value, out var feed) && await news.ReadModelFeedRevisionAsync(feed, ct) is { } revision
            ? new(new(feed), revision) : null;

    public override string Describe(AgentFeedResource resource) => $"Feed: {resource.FeedId}";
}

internal sealed class ReadAgentNews(NewsSubscriptionStore news) : IAgentToolHandler<AgentFeedResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentFeedResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentFeedResource resource, RecentItemsArguments arguments,
        CancellationToken ct) => [.. (await news.ReadModelFeedExcerptsAsync(resource.FeedId, arguments.GetCount(), ct))
            .Select(entry => new AgentReadItem(AgentExcerpts.Item(entry.Key, entry.Title, entry.Timestamp, entry.Excerpt), entry.Url))];
}

internal static class NewsAgentTools
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddNewsAgentTools()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(ReadAgentNews)))
                return builder;

            services.TryAddKeyedScoped<AgentToolScopeProvider>(typeof(AgentFeedResource),
                (provider, _) => UserNews.Of(provider.GetRequiredService<ITayOsUser>()).AgentScope);
            services.TryAddScoped(provider => UserNews.Of(provider.GetRequiredService<ITayOsUser>()).AgentReader);
            return builder.AddAgentTool<ReadAgentNews, AgentFeedResource, RecentItemsArguments, AgentExcerpts>(
                "tayos.news", "Read recent saved public News excerpts from the selected feed. Limit 1-10, default 5.",
                RecentItemsArguments.Valid, AgentExcerpts.Valid,
                (reader, context, ct) => reader.ReadItemsAsync(context.Resource, new(), ct));
        }
    }
}
