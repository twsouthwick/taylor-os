
using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Mail;

internal sealed class DigestMessagesJobHandler(TimeProvider time) : IJobHandler<DashboardJobPayload>
{
    internal const string DefaultModel = "copilot-default";

    private static readonly AgentRequest Request = new("tayos-messages-digest", MessageDigestWorkflow.Instructions,
        AiReplies.Schema(MessageDigestWorkflow.ResponseSchema));

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var agents = context.User.Features.GetRequiredFeature<IChatClient>();
        var store = UserMail.Of(context.User).DigestStore;
        var lease = context.Job.Lease;
        var workflow = new MessageDigestWorkflow(context.User.Mail.Threads, time);
        var model = agents.GetService<ChatClientMetadata>()?.DefaultModelId is { Length: > 0 } configured ? configured : DefaultModel;
        var previous = await store.ReadAsync(cancellationToken);
        (MessageDigest Digest, string Message) result;
        try
        {
            result = await workflow.RefreshAsync(context.Job.Id, model, previous, GenerateReplyAsync, cancellationToken);
        }
        catch (InvalidDigestReplyException)
        {
            throw AiReplies.InvalidOutput();
        }

        var (digest, message) = result;
        await store.SaveAsync(new MailJobLease(lease.OwnerId, lease.JobId, lease.Token), digest, cancellationToken);

        var summary = new TabSummary($"{context.Job.Id}-digest", payload.Title, message, Source: payload.Source);
        return new JobOutcome(new JobResult([summary], [], 1, 0), message);

        async Task<string?> GenerateReplyAsync(Func<string> buildPrompt, CancellationToken ct)
        {
            var (_, reply) = await AiJobFailures.RunAsync(() => AiRuns.RunAsync(agents, Request, _ => Task.FromResult(buildPrompt), static build => build(), ct), ct);
            return reply?.Text;
        }
    }
}
