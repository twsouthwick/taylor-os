using Microsoft.Extensions.Options;
using TayOs.Application;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class DigestMessagesJobHandler(IAgentFactory agents, MessageDigestWorkflow workflow, IMessageDigestStore store,
    IOptions<CopilotOptions> options, TimeProvider timeProvider) : IJobHandler<DashboardJobPayload>
{
    internal const string DefaultModel = "copilot-default";

    private static readonly AgentRequest Request = new("tayos-messages-digest", MessageDigestWorkflow.Instructions,
        CopilotReplies.Schema(MessageDigestWorkflow.ResponseSchema));

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken cancellationToken)
    {
        var ownerId = execution.OwnerId;
        var model = options.Value.Model is { Length: > 0 } configured ? configured : DefaultModel;
        var previous = await store.ReadAsync(ownerId, cancellationToken);
        (MessageDigest Digest, string Message) result;
        try
        {
            result = await workflow.RefreshAsync(ownerId, execution.Id, model, previous, GenerateReplyAsync, cancellationToken);
        }
        catch (InvalidDigestReplyException)
        {
            throw CopilotReplies.InvalidOutput();
        }

        var (digest, message) = result;
        await store.SaveAsync(execution.Lease, digest, cancellationToken);

        var summary = new TabSummary($"{execution.Id}-digest", payload.Title, message, Source: payload.Source);
        return new JobOutcome(new JobResult([summary], [], 1, 0), message);

        async Task<string?> GenerateReplyAsync(Func<string> buildPrompt, CancellationToken ct)
        {
            var (_, reply) = await CopilotJobFailures.RunAsync(() => CopilotRuns.RunAsync(agents, options.Value, timeProvider,
                ownerId, Request, _ => Task.FromResult(buildPrompt), static build => build(), ct), ct);
            return reply?.Text;
        }
    }
}
