using TayOs.Plugins;

namespace TayOs.Testing.Plugin;

public interface ITestAgentReadSource
{
    Task<string> ReadAsync(Guid owner, AgentToolResource resource, CancellationToken ct);
}

public static class TestAgentTools
{
    public const string Feed = "test.feed";
    public const string Mail = "test.account";

    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTestAgentTools() =>
            builder.AddAgentTool<ReadFeed, AgentFeedResource, Arguments, Result>(Feed, "Read a synthetic feed.", Valid, Valid)
                .AddAgentTool<ReadAccount, AgentAccountResource, Arguments, Result>(Mail, "Read a synthetic account.", Valid, Valid);
    }

    private static bool Valid(Arguments args) => args.Limit is >= 1 and <= 3;
    private static bool Valid(Result result) => !string.IsNullOrWhiteSpace(result.Excerpt);

    public sealed record Arguments(int Limit = 1);
    public sealed record Result(string Excerpt);

    private sealed class ReadFeed(ITestAgentReadSource source) : IAgentToolHandler<AgentFeedResource, Arguments, Result>
    {
        public async Task<Result> ReadAsync(AgentToolContext<AgentFeedResource> context, Arguments args, CancellationToken ct) =>
            new(await source.ReadAsync(context.OwnerId, context.Resource, ct));
    }

    private sealed class ReadAccount(ITestAgentReadSource source) : IAgentToolHandler<AgentAccountResource, Arguments, Result>
    {
        public async Task<Result> ReadAsync(AgentToolContext<AgentAccountResource> context, Arguments args, CancellationToken ct) =>
            new(await source.ReadAsync(context.OwnerId, context.Resource, ct));
    }
}
