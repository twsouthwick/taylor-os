using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Ai;

namespace TayOs.Services;

/// <summary>
/// Gives modules the current owner's Copilot turns as an <see cref="IChatClient"/>. Each call is one short-lived Copilot
/// session bounded by <see cref="CopilotOptions.RunTimeout"/>, with only the tools the caller passed; Copilot failures
/// become durable job failures.
/// </summary>
internal sealed class CopilotChatClient(IAgentFactory agents, IOptions<CopilotOptions> options, TimeProvider time,
    ICurrentUser currentUser) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default)
    {
        var name = chatOptions?.AdditionalProperties?.TryGetValue(AiChatOptions.AgentName, out var value) == true
            && value is string { Length: > 0 } agentName ? agentName : "tayos-chat";
        var request = new AgentRequest(name, chatOptions?.Instructions ?? string.Empty,
            (chatOptions?.ResponseFormat as ChatResponseFormatJson)?.Schema)
        {
            Tools = chatOptions?.Tools?.OfType<AIFunction>().ToArray() ?? [],
            DiscardSessionFiles = chatOptions?.AdditionalProperties?.TryGetValue(AiChatOptions.DiscardSessionFiles, out var discard) == true
                && discard is true
        };
        var prompt = string.Join("\n\n", messages.Select(message => message.Text));
        var check = chatOptions?.AdditionalProperties?.TryGetValue(AiChatOptions.BeforeDispatch, out var configured) == true
            ? configured as Func<CancellationToken, Task> : null;
        // The caller's check decides why a request stopped, so its exception is passed through unchanged.
        Exception? stopped = null;
        Func<CancellationToken, Task>? beforeDispatch = check is null ? null : async ct =>
        {
            try
            {
                await check(ct);
            }
            catch (Exception exception)
            {
                stopped = exception;
                throw;
            }
        };
        try
        {
            var (_, reply) = await CopilotRuns.RunAsync(agents, options.Value, time, currentUser.User.Id, request,
                _ => Task.FromResult(true), _ => prompt, cancellationToken, beforeDispatch);
            return new ChatResponse([.. reply!.Messages]) { ModelId = options.Value.Model };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not JobFailureException && !ReferenceEquals(exception, stopped))
        {
            throw CopilotJobFailures.Map(exception);
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? chatOptions = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Copilot turns for jobs aren't streamed.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("copilot", defaultModelId: options.Value.Model)
        : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

}

internal static class CopilotChatClientExtensions
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddCopilotChatClient()
        {
            services.TryAddScoped<IChatClient, CopilotChatClient>();
            return services;
        }
    }
}
