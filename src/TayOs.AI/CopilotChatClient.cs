using Microsoft.Extensions.Options;

namespace TayOs.Ai;

/// <summary>
/// Gives modules one user's Copilot turns as an <see cref="IChatClient"/>. Each call is one short-lived Copilot session
/// bounded by <see cref="CopilotOptions.RunTimeout"/>, with only the tools the caller passed; Copilot failures become
/// durable job failures. <see cref="UserCopilotLink"/> creates it for the user and the user's host disposes it, after
/// which it starts no more turns.
/// </summary>
internal sealed class CopilotChatClient(IAgentFactory agents, IOptions<CopilotOptions> options, TimeProvider time,
    ITayOsUser user) : IChatClient
{
    internal static IntegrationProvider Provider { get; } = new("copilot", "GitHub Copilot");

    private volatile bool _disposed;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await user.Providers.RequireEnabledAsync(Provider, cancellationToken);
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
            var (_, reply) = await CopilotRuns.RunAsync(agents, options.Value, time, user.Id, request,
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

    // The user's host owns the client through Lifetime; a scope that handed it out mustn't close it.
    public void Dispose()
    {
    }

    /// <summary>Closes the client when its user's host is disposed.</summary>
    internal IAsyncDisposable Lifetime => new Closer(this);

    private sealed class Closer(CopilotChatClient client) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            client._disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

internal static class CopilotChatClientExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Forwards the shared <see cref="IChatClient"/> to the scope's user's client, for modules that still take it from
        /// DI. The registration binds no owner; <see cref="UserCopilotLink"/> creates the client for the user.
        /// </summary>
        internal IServiceCollection AddCopilotChatClient()
        {
            services.TryAddScoped<IChatClient>(provider => provider.GetRequiredService<ITayOsUser>().Features.Get<IChatClient>()
                ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with a Copilot chat client."));
            return services;
        }
    }
}
