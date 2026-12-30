using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Mail;

internal sealed class InboxTriageJob(TimeProvider clock, ITransientFailureDetector failures) : IJobHandler<JobPayload<Guid>>
{
    private const int BatchSize = 8;
    private static readonly TimeSpan ThreadDeadline = TimeSpan.FromMinutes(3);

    internal static JobPayload<Guid> ReadPayload(string json) => JobPayload<Guid>.Read(json);

    public async Task<JobOutcome> RunAsync(JobPayload<Guid> payload, JobContext context, CancellationToken ct)
    {
        var alias = context.Job.ConnectionAlias ?? throw new InvalidOperationException("Inbox triage requires a connection.");
        var consent = payload.Input;
        var inference = new InboxTriageInference(context.User.Features.GetRequiredFeature<IChatClient>());
        var lease = new InboxTriageLease(context.Job.Lease.OwnerId, context.Job.Lease.JobId, context.Job.Lease.Token);
        var mail = UserMail.Of(context.User);
        var (store, accounts) = (mail.TriageRunStore, mail.Accounts);
        try
        {
            if (await store.BeginAsync(lease, alias, consent, ct) is not { } attempt)
                return new(new JobResult([], [], 0, 0), "The Inbox is already up to date.");
            var grant = await accounts.GetGrantAsync(alias, ct)
                ?? throw new JobReconnectException("Reconnect the mailbox in Accounts before triaging it.");
            if (grant.Revision != attempt.Grant || (grant.Access & ConnectedAccountAccess.MailRead) == 0)
                throw new InboxTriageSupersededException();

            var conversations = (await accounts.BindAsync(grant, ct))?.Conversations
                ?? throw new JobReconnectException("This mailbox does not support automatic triage.");
            var checkedCount = 0;
            for (; checkedCount < BatchSize; checkedCount++)
            {
                if (await store.ReadNextAsync(alias, attempt, ct) is not { } thread)
                {
                    await store.SaveStepAsync(lease, alias, attempt, null, null, null, ct);
                    return new(new JobResult([], [], checkedCount, 0), "Inbox triage sweep finished. See Today for briefing freshness.");
                }

                IReadOnlyDictionary<string, SavedTriage>? results = null;
                string? error = null;
                using var deadline = new CancellationTokenSource(ThreadDeadline, clock);
                using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                try
                {
                    // The attempt is rechecked around every token the feature obtains, and before a rejected token is renewed.
                    var messages = await conversations.ReadAsync(thread, AuthorizeAsync, run.Token);
                    var hash = inference.Fingerprint(messages, thread.Targets);
                    if (!thread.Targets.All(t => t.Fingerprint == hash))
                        results = await inference.SummarizeAsync(grant.Revision, hash, messages, thread.Targets, AuthorizeAsync, run.Token);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    error = "A conversation exceeded the processing budget. Its last good summary was kept.";
                }
                catch (JobFailedException ex)
                {
                    error = ex.UserMessage;
                    context.Log.LogWarning("A conversation was not updated ({ErrorCode}).", ex.ErrorCode);
                }
                catch (Exception ex) when (ex is AccountProviderException { Failure: AccountProviderFailure.Incomplete }
                    || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                {
                    var incomplete = InboxConversationReader.IncompleteThread();
                    error = incomplete.UserMessage;
                    context.Log.LogWarning("A conversation was not updated ({ErrorCode}).", incomplete.ErrorCode);
                }
                await store.SaveStepAsync(lease, alias, attempt, thread, results, error, ct);
            }
            return new(new JobResult([], [], checkedCount, 0), "An Inbox triage batch finished; remaining conversations will continue in the background.");

            Task AuthorizeAsync(CancellationToken token) => store.CheckAsync(lease, alias, attempt, token);
        }
        catch (InboxTriageSupersededException ex)
        {
            throw new JobFailedException(InboxTriageSupersededException.ErrorCode, ex.Message);
        }
        catch (InboxTriageChangedException ex)
        {
            throw new TransientJobException(ex.Message, "inbox_changed");
        }
        catch (InboxTriageReconnectException ex)
        {
            throw new JobReconnectException(ex.Message);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            throw new JobReconnectException("Reconnect the mailbox in Accounts before triaging it.");
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new TransientJobException("The provider could not return the complete conversation.", "triage_provider_unavailable");
        }
        catch (Exception ex) when (failures.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            throw new TransientJobException("Taylor OS could not save the briefing right now.", "database_unavailable");
        }
    }
}
