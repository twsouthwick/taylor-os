using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using TayOs.Ai;
using TayOs.Application;

namespace TayOs.Services;

/// <summary>
/// Runs one short-lived, tool-free Copilot turn for a job. One deadline covers authorization, agent start-up, the input
/// read and the run, so a stalled step can't keep the job (and its lease) alive.
/// </summary>
internal static class CopilotRuns
{
    /// <summary>
    /// Reads the job's input, then runs one turn with the prompt built from it. When <paramref name="prompt"/> returns
    /// null there is nothing to send, and no session is started.
    /// </summary>
    public static async Task<(TInput Input, AgentResponse? Reply)> RunAsync<TInput>(IAgentFactory agents,
        CopilotOptions options, TimeProvider timeProvider, Guid ownerId, AgentRequest request,
        Func<CancellationToken, Task<TInput>> read, Func<TInput, string?> prompt, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeDispatch = null)
    {
        // WaitAsync bounds steps that don't observe the token.
        using var deadline = new CancellationTokenSource(options.RunTimeout, timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var agent = await CreateAgentAsync(agents, ownerId, request, timeout.Token);
            try
            {
                var input = await read(timeout.Token);
                if (prompt(input) is not { } text)
                {
                    return (input, null);
                }

                var session = await agent.CreateSessionAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
                if (beforeDispatch is not null) await beforeDispatch(timeout.Token).WaitAsync(timeout.Token);
                var response = await agent.RunAsync(text, session, cancellationToken: timeout.Token).WaitAsync(timeout.Token);
                if (response.Messages.SelectMany(message => message.Contents)
                    .Any(content => content is FunctionCallContent or FunctionResultContent))
                {
                    throw new AgentToolUseException();
                }

                return (input, response);
            }
            finally
            {
                if (agent is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync();
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new CopilotServiceException(CopilotFailure.Timeout);
        }
    }

    private static async Task<AIAgent> CreateAgentAsync(IAgentFactory agents, Guid ownerId, AgentRequest request,
        CancellationToken cancellationToken)
    {
        var creating = agents.CreateAsync(ownerId, request, cancellationToken).AsTask();
        try
        {
            return await creating.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // If the factory ignored cancellation, dispose the agent when it still arrives after the deadline.
            _ = creating.ContinueWith(static async task =>
            {
                if (task.IsCompletedSuccessfully && task.Result is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync();
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}

/// <summary>Adapts structured reply handling to the Copilot SDK and durable job failures.</summary>
internal static class CopilotReplies
{
    public static T Parse<T>(AgentResponse? response) where T : class
    {
        try
        {
            return StructuredAiReply.Parse<T>(response?.Text);
        }
        catch (JsonException)
        {
            throw InvalidOutput();
        }
    }

    public static string Clean(string value, int maxLength) => StructuredAiReply.Clean(value, maxLength);

    public static JobFailedException InvalidOutput() => new("invalid_ai_output",
        "Copilot returned a result that didn't pass validation, so nothing was saved. Try again later.");

    public static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
