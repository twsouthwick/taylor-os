namespace TayOs.Tests.Unit;

/// <summary>A chat client whose replies come from a test delegate, which can call the run's tools like a model would.</summary>
internal sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> respond)
    : IChatClient
{
    private int _calls;

    public FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, Task<ChatResponse>> respond)
        : this((messages, options, _) => respond(messages, options))
    {
    }

    /// <summary>How many model calls the run made.</summary>
    public int Calls => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        return respond(messages, options, cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    public static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));
}
