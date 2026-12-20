using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.AgentRuns;

namespace TayOs.Services.News;

internal static class NewsDigestAgent
{
    internal const string Id = "tayos.news-digest";
    internal const string Version = "1";
    internal const string ActionTitle = "Refresh News digest";

    internal static bool Matches(AgentDefinitionSnapshot definition) =>
        definition.BuiltInTitle is not null && definition.Id == Id && definition.Revision == Version;

    internal static JobFailedException EntryPointRequired() => new("news_digest_entry_point",
        "Start this digest from News → Grouped digest.");

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddNewsDigestAgent(string lane)
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<DigestNewsJobHandler>();
            services.TryAddScoped<INewsGroupedDigestStore, NewsGroupedDigestStore>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, NewsDigestAdmission>());
            return builder.AddBuiltInAgent(new(Id, Version, "News digest",
                    "Group eligible saved articles across your public feeds. Start from News → Grouped digest.",
                    DigestNewsJobHandler.Instructions, []))
                .AddJob<JsonElement, NewsDigestDispatch>(NewsJobKinds.DigestNews, replaySafe: true,
                    lane: lane, coalescing: JobCoalescing.SameKind, connection: JobConnection.None);
        }
    }
}

internal sealed class NewsDigestAdmission(AgentRunAdmission admission, IOptionsMonitor<AgentRunOptions> options) : IJobAdmissionPolicy
{
    public JobKind Kind => NewsJobKinds.DigestNews;

    public async Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.Detail is null)
        {
            throw NewsDigestAgent.EntryPointRequired();
        }
        if (!options.CurrentValue.AllowHostedInference)
        {
            throw AgentRunJobHandler.InferenceDisabled();
        }
        var input = AgentRunAdmission.Read(request);
        var decision = await admission.AdmitAsync(request, input, Kind, db, ct);
        return decision with
        {
            // Legacy workers expect a JSON object. A bare snapshot reference cannot be mistaken for an unprotected request.
            Payload = JsonSerializer.Serialize(input.SnapshotId)
        };
    }
}

internal sealed class NewsDigestDispatch(AgentRunJobHandler runs, DigestNewsJobHandler digest) : IJobHandler<JsonElement>
{
    public Task<JobOutcome> RunAsync(JsonElement payload, JobExecution execution, CancellationToken ct)
    {
        if (payload.ValueKind == JsonValueKind.String && payload.TryGetGuid(out var snapshotId) && snapshotId != Guid.Empty)
        {
            return runs.RunDigestAsync(snapshotId, execution, digest, ct);
        }
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(nameof(DashboardJobPayload.Source), out var source)
            && source.ValueKind == JsonValueKind.String && source.GetString() == NewsRefreshRequest.Source)
        {
            return runs.RunDigestAsync(null, execution, digest, ct);
        }
        throw AgentRunStore.UnreadableConfiguration();
    }
}
