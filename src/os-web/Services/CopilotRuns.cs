using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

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

/// <summary>Strict parsing and cleaning shared by every Copilot reply. Anything unexpected fails closed.</summary>
internal static class CopilotReplies
{
    private static readonly JsonSerializerOptions ReplyOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow
    };

    /// <summary>Reads exactly one JSON object (optionally in a code fence) with no unknown properties.</summary>
    public static T Parse<T>(AgentResponse? response) where T : class
    {
        var text = response?.Text?.Trim() ?? string.Empty;
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length > 6)
        {
            var firstLine = text.IndexOf('\n');
            text = firstLine < 0 ? string.Empty : text[(firstLine + 1)..^3].Trim();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, ReplyOptions) ?? throw InvalidOutput();
        }
        catch (JsonException)
        {
            throw InvalidOutput();
        }
    }

    /// <summary>Collapses whitespace and control characters and trims to <paramref name="maxLength"/>.</summary>
    public static string Clean(string value, int maxLength)
    {
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        var space = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(character);
            if (builder.Length >= maxLength)
            {
                break;
            }
        }

        return builder.ToString();
    }

    public static JobFailedException InvalidOutput() => new("invalid_ai_output",
        "Copilot returned a result that didn't pass validation, so nothing was saved. Try again later.");

    public static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
