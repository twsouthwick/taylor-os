using Microsoft.Extensions.AI;
using TayOs.Ai;

namespace TayOs.Testing.Fakes;

/// <summary>Returns scripted replies and runs the caller's dispatch check before recording a send.</summary>
public sealed class ScriptedChatClient(params object[] script) : IChatClient
{
    private readonly Queue<object> _script = new(script);
    private readonly List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> _runs = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Runs
    {
        get
        {
            lock (_gate)
                return _runs.ToArray();
        }
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.AdditionalProperties?.TryGetValue(AiChatOptions.BeforeDispatch, out var check) == true
            && check is Func<CancellationToken, Task> beforeDispatch)
            await beforeDispatch(cancellationToken);

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _runs.Add((messages.ToArray(), options));
            if (!_script.TryDequeue(out var reply))
                throw new InvalidOperationException("The fake chat client has no scripted reply left.");
            return reply switch
            {
                string text => new ChatResponse(new ChatMessage(ChatRole.Assistant, text)),
                ChatResponse response => response,
                Exception error => throw error,
                _ => throw new InvalidOperationException("Unexpected scripted reply.")
            };
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata("fake", defaultModelId: "fixture-model")
            : null;

    public void Dispose()
    {
    }
}
