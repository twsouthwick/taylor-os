using System.Text.Json;

namespace TayOs.Mail;

/// <summary>
/// One kind of AI work. <paramref name="ResponseSchema"/> is a strict JSON Schema for the reply; callers still validate
/// every reply because the schema is a request to the model, not a guarantee.
/// </summary>
internal sealed record AgentRequest(string Name, string Instructions, JsonElement? ResponseSchema = null)
{
    /// <summary>
    /// The only tools the model may call during its turn. Each one must be read-only or only record a proposal in memory.
    /// Empty means no tools.
    /// </summary>
    public IReadOnlyList<AIFunction> Tools { get; init; } = [];
}

/// <summary>
/// Runs one short-lived turn through the host's <see cref="IChatClient"/>. The host bounds the turn, maps its own service
/// failures to job failures and rejects tool use the request didn't allow.
/// </summary>
internal static class AiRuns
{
    /// <summary>
    /// Reads the job's input, then runs one turn with the prompt built from it. When <paramref name="prompt"/> returns
    /// null there is nothing to send, and no request is made. <paramref name="beforeDispatch"/> runs before the request
    /// and is passed to the chat client to run again right before it sends the prompt.
    /// </summary>
    public static async Task<(TInput Input, ChatResponse? Reply)> RunAsync<TInput>(IChatClient chat, AgentRequest request,
        Func<CancellationToken, Task<TInput>> read, Func<TInput, string?> prompt, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeDispatch = null)
    {
        var input = await read(cancellationToken);
        if (prompt(input) is not { } text)
        {
            return (input, null);
        }

        if (beforeDispatch is not null) await beforeDispatch(cancellationToken);
        var options = new ChatOptions
        {
            Instructions = request.Instructions,
            Tools = request.Tools.Count == 0 ? null : [.. request.Tools],
            AdditionalProperties = new() { [AiChatOptions.AgentName] = request.Name }
        };
        if (beforeDispatch is not null)
        {
            options.AdditionalProperties[AiChatOptions.BeforeDispatch] = beforeDispatch;
        }
        if (request.ResponseSchema is { } schema)
        {
            options.ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, request.Name);
        }
        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, text)], options, cancellationToken);
        return (input, response);
    }
}

/// <summary>Validates structured replies and maps their failures to durable job failures.</summary>
internal static class AiReplies
{
    public static T Parse<T>(ChatResponse? response) where T : class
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

/// <summary>
/// Keeps job failures the host's chat client and the module raise, and fails closed with a prompt-free message on
/// anything else.
/// </summary>
internal static class AiJobFailures
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> run, CancellationToken cancellationToken)
    {
        try
        {
            return await run();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JobFailureException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ProviderDisabledException or InboxTriageSupersededException or InboxTriageReconnectException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Failed();
        }
    }

    public static JobFailedException Failed() =>
        new("ai_failed", "Copilot couldn't complete this job. Nothing was saved.");
}
