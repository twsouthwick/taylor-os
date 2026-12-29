using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TayOs.Services;

namespace TayOs.Ai;

/// <summary>Reads and cleans an AI model's structured JSON reply. Treat the reply as untrusted input.</summary>
public static class StructuredAiReply
{
    private static readonly JsonSerializerOptions ReplyOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow
    };

    /// <summary>Reads exactly one JSON object (optionally in a code fence) with no unknown properties.</summary>
    public static T Parse<T>(string? reply) where T : class
    {
        var text = reply?.Trim() ?? string.Empty;
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length > 6)
        {
            var firstLine = text.IndexOf('\n');
            text = firstLine < 0 ? string.Empty : text[(firstLine + 1)..^3].Trim();
        }

        return JsonSerializer.Deserialize<T>(text, ReplyOptions) ?? throw new JsonException("The reply was JSON null.");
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
                // A separator needs room for the character after it.
                if (builder.Length + 1 >= maxLength)
                {
                    break;
                }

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
}

/// <summary>
/// Maps a job's AI reply and failures to durable job failures. Job failures raised by the host's chat client or the caller
/// are kept; anything else fails closed with a credential- and prompt-free message.
/// </summary>
public static class AiJobReplies
{
    /// <summary>
    /// Runs <paramref name="run"/>, keeping cancellation and job failures and mapping anything else. Cancellation ends the
    /// wait even if the chat client ignores it, so a job deadline holds for any <c>IChatClient</c>.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> run, CancellationToken cancellationToken)
    {
        try
        {
            return await run().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JobFailureException or ProviderDisabledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Failed();
        }
    }

    public static string Clean(string value, int maxLength) => StructuredAiReply.Clean(value, maxLength);

    public static JobFailedException Failed() =>
        new("ai_failed", "Copilot couldn't complete this job. Nothing was saved.");

    public static JobFailedException InvalidOutput() => new("invalid_ai_output",
        "Copilot returned a result that didn't pass validation, so nothing was saved. Try again later.");

    public static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>Keys modules set in <c>ChatOptions.AdditionalProperties</c> for the host's chat client.</summary>
public static class AiChatOptions
{
    /// <summary>The stable name of the agent a request runs as, such as "tayos-mail-classifier".</summary>
    public const string AgentName = "tayos.agent";

    /// <summary>
    /// A <c>Func&lt;CancellationToken, Task&gt;</c> the host's chat client runs after the session has started and
    /// immediately before it sends the prompt. It throws to stop the request, for example when consent was revoked
    /// while the session was starting.
    /// </summary>
    public const string BeforeDispatch = "tayos.beforeDispatch";

    /// <summary>
    /// <c>true</c> when the host must not keep the request's session files, memory or embeddings after the turn, for requests
    /// whose prompt carries private source data.
    /// </summary>
    public const string DiscardSessionFiles = "tayos.discardSessionFiles";

    /// <summary>A host-supplied <see cref="TimeSpan"/> for a turn that must wait for nested inference.</summary>
    public const string TurnTimeout = "tayos.turnTimeout";

    /// <summary><c>true</c> for turns whose prompts, tools and replies must not be published in the job journal.</summary>
    public const string SuppressSessionJournal = "tayos.suppressSessionJournal";
}
