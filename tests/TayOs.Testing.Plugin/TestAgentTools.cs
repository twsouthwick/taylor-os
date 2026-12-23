using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Testing.Plugin;

public interface ITestAgentReadSource
{
    Task<string> ReadAsync(Guid owner, AgentToolResource resource, CancellationToken ct);
    Task<Guid?> ReadRevisionAsync(Guid owner, AgentToolResource resource, CancellationToken ct);
    IReadOnlyList<AgentToolScopeOption> List(Guid owner, Type resourceType);
}

public static class TestAgentTools
{
    public const string Feed = "test.feed";
    public const string Mail = "test.account";
    public const string Named = "test.named";

    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTestAgentTools(bool listPluginSources = false)
        {
            builder.AddAgentTool<ReadFeed, AgentFeedResource, Arguments, Result>(Feed, "Read a synthetic feed.", Valid, Valid,
                    (handler, context, ct) => handler.ReadBriefingAsync(context, ct))
                .AddAgentTool<ReadAccount, AgentAccountResource, Arguments, Result>(Mail, "Read a synthetic account.", Valid, Valid)
                .AddAgentTool<ReadNamed, NamedResource, Arguments, Result>(Named, "Read a synthetic named source.", Valid, Valid)
                .AddAgentToolScope<AgentFeedResource, FeedScope>()
                .AddAgentToolScope<AgentAccountResource, AccountScope>();
            return listPluginSources ? builder.AddAgentToolScope<NamedResource, ListedScope>()
                : builder.AddAgentToolScope<NamedResource, NamedScope>();
        }
    }

    private static bool Valid(Arguments args) => args.Limit is >= 1 and <= 3;
    private static bool Valid(Result result) => !string.IsNullOrWhiteSpace(result.Excerpt);

    public sealed record Arguments(int Limit = 1);
    public sealed record Result(string Excerpt);
    public sealed record NamedResource(string Key) : AgentToolResource;

    private abstract class TestScope<TResource>(ICurrentUser user, ITestAgentReadSource source) : AgentToolScopeProvider<TResource>
        where TResource : AgentToolResource
    {
        protected abstract TResource? Parse(string value);

        public override Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct) =>
            Task.FromResult(source.List(user.User.Id, ResourceType));

        public override async Task<AgentToolResourceGrant<TResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct) =>
            ownerId == user.User.Id && Parse(value) is { } resource
                && await source.ReadRevisionAsync(ownerId, resource, ct) is { } revision ? new(resource, revision) : null;
    }

    private sealed class FeedScope(ICurrentUser user, ITestAgentReadSource source) : TestScope<AgentFeedResource>(user, source)
    {
        public override string ScopeLabel => "Public feed";
        protected override AgentFeedResource? Parse(string value) => Guid.TryParse(value, out var id) ? new(id) : null;
        public override string Describe(AgentFeedResource resource) => $"Feed: {resource.FeedId}";
    }

    private sealed class AccountScope(ICurrentUser user, ITestAgentReadSource source) : TestScope<AgentAccountResource>(user, source)
    {
        public override string ScopeLabel => "Connected mailbox account";
        protected override AgentAccountResource Parse(string value) => new(value);
        public override string Describe(AgentAccountResource resource) => $"Account: {resource.Alias}";
    }

    private class NamedScope(ICurrentUser user, ITestAgentReadSource source) : TestScope<NamedResource>(user, source)
    {
        public override bool IsNamed => true;
        public override string ScopeLabel => $"Plugin source: {nameof(NamedResource)}";
        protected override NamedResource Parse(string value) => new(value);
        public override string Describe(NamedResource resource) => "Selected plugin source";
    }

    private sealed class ListedScope(ICurrentUser user, ITestAgentReadSource source) : NamedScope(user, source)
    {
        public override bool IsNamed => false;
    }

    private sealed class ReadFeed(ITestAgentReadSource source) : IAgentToolHandler<AgentFeedResource, Arguments, Result>
    {
        public async Task<Result> ReadAsync(AgentToolContext<AgentFeedResource> context, Arguments args, CancellationToken ct) =>
            new(await source.ReadAsync(context.OwnerId, context.Resource, ct));

        public async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<AgentFeedResource> context, CancellationToken ct) =>
            await source.ReadAsync(context.OwnerId, context.Resource, ct) is { Length: > 0 } text
                ? [new(AgentExcerpts.Item("feed-item", "Synthetic feed item", null, text), "https://feed.example.test/item")]
                : [];
    }

    private sealed class ReadAccount(ITestAgentReadSource source) : IAgentToolHandler<AgentAccountResource, Arguments, Result>
    {
        public async Task<Result> ReadAsync(AgentToolContext<AgentAccountResource> context, Arguments args, CancellationToken ct) =>
            new(await source.ReadAsync(context.OwnerId, context.Resource, ct));
    }

    private sealed class ReadNamed(ITestAgentReadSource source) : IAgentToolHandler<NamedResource, Arguments, Result>
    {
        public async Task<Result> ReadAsync(AgentToolContext<NamedResource> context, Arguments args, CancellationToken ct) =>
            new(await source.ReadAsync(context.OwnerId, context.Resource, ct));
    }
}
