using System.Text.Json;

namespace TayOs.News;

internal static class NewsDigestAgent
{
    internal static AgentWorkflow Workflow { get; } = new(new("tayos.news-digest", "1", "News digest",
            "Group eligible saved articles across your public feeds. Start from News → Grouped digest.",
            DigestNewsJobHandler.Instructions, []),
        NewsJobKinds.DigestNews, NewsRefreshRequest.Source, "Refresh News digest",
        "news_digest_entry_point", "Start this digest from News → Grouped digest.")
    {
        ResultProjector = ProjectResult
    };

    /// <summary>Shows the digest's statements, one paragraph per development, with each distinct source as a link.</summary>
    internal static AgentWorkflowResult? ProjectResult(JobResult result, string message)
    {
        if (result.GetNewsDigest() is not { } digest)
        {
            return null;
        }
        var text = digest.Developments.Count == 0 ? message
            : string.Join("\n\n", digest.Developments.Select(development => string.Join(" ",
                development.Statements.Select(statement => statement.Text))));
        var links = digest.Developments.SelectMany(development => development.Sources)
            .Select(source => new AgentRunSource(source.Publisher, source.Url)).Distinct().ToArray();
        return new(text, links);
    }

    internal static JobFailedException AgentRunsUnavailable() => new("agent_runs_unavailable",
        "Agent runs aren't available on this Taylor OS server, so the News digest can't start.");

    internal static JobFailedException UnreadableConfiguration() => new("agent_run_configuration",
        "The saved agent run configuration cannot be read. Start a new run with a configured definition.");

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddNewsDigestAgent(string lane)
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<DigestNewsJobHandler>();
            services.TryAddScoped<INewsGroupedDigestStore, NewsGroupedDigestStore>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, NewsDigestAdmission>());
            return builder.AddAgentWorkflow(Workflow)
                .AddJob<JsonElement, NewsDigestDispatch>(NewsJobKinds.DigestNews, replaySafe: true,
                    lane: lane, coalescing: JobCoalescing.SameKind, connection: JobConnection.None, recordCopilotSessions: false,
                    connectionNotUsedMessage: "The News digest does not use a mailbox connection.");
        }
    }
}

/// <summary>Admits the digest through agent runs, which check its approval and whether hosted inference is allowed.</summary>
internal sealed class NewsDigestAdmission(IAgentWorkflowRuns? runs = null) : IJobAdmissionPolicy
{
    public JobKind Kind => NewsJobKinds.DigestNews;

    public Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct) =>
        request.Detail is null ? throw NewsDigestAgent.Workflow.EntryPointRequired()
        : (runs ?? throw NewsDigestAgent.AgentRunsUnavailable()).AdmitAsync(NewsDigestAgent.Workflow, request, db, ct);
}

internal sealed class NewsDigestDispatch(DigestNewsJobHandler digest, IAgentWorkflowRuns? runs = null) : IJobHandler<JsonElement>
{
    public Task<JobOutcome> RunAsync(JsonElement payload, JobContext context, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.String || !payload.TryGetGuid(out var snapshotId) || snapshotId == Guid.Empty)
        {
            throw NewsDigestAgent.UnreadableConfiguration();
        }
        return (runs ?? throw NewsDigestAgent.AgentRunsUnavailable())
            .RunAsync(NewsDigestAgent.Workflow, snapshotId, context, digest.RunAsync, ct);
    }
}
