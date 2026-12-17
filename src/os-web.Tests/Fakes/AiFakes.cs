using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using TayOs.Services;

namespace TayOs.Tests.Fakes;

/// <summary>
/// A deterministic Microsoft Agent Framework agent. Each run returns the next scripted reply (or
/// throws it, for failure scenarios) and records the messages it received. It never contacts Copilot.
/// </summary>
internal sealed class FakeAIAgent(params object[] script) : AIAgent
{
    private readonly Queue<object> _script = new(script);

    public List<IReadOnlyList<ChatMessage>> Runs { get; } = [];

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<AgentSession>(new FakeAgentSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(JsonElement serializedState,
        JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new FakeAgentSession());

    protected override Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Runs.Add([.. messages]);
        if (!_script.TryDequeue(out var next))
        {
            throw new InvalidOperationException("The fake agent has no scripted reply left.");
        }

        return next switch
        {
            Exception exception => Task.FromException<AgentResponse>(exception),
            string text => Task.FromResult(new AgentResponse(new ChatMessage(ChatRole.Assistant, text))),
            AgentResponse response => Task.FromResult(response),
            Func<CancellationToken, Task<AgentResponse>> run => run(cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported scripted reply: {next.GetType().Name}.")
        };
    }

    /// <summary>A scripted reply that never completes until the run is cancelled.</summary>
    public static Func<CancellationToken, Task<AgentResponse>> WaitForCancellation { get; } = async ct =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("Unreachable.");
    };

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await RunCoreAsync(messages, session, options, cancellationToken);
        foreach (var update in response.ToAgentResponseUpdates())
        {
            yield return update;
        }
    }

    private sealed class FakeAgentSession : AgentSession;
}

internal sealed class FakeAgentFactory(AIAgent agent) : IAgentFactory
{
    public List<(Guid OwnerId, AgentRequest Request)> Requests { get; } = [];

    public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add((ownerId, request));
        return ValueTask.FromResult(agent);
    }
}

/// <summary>Owner-keyed synthetic mail. Reads are recorded so tests can prove owner scoping.</summary>
internal sealed class FakeMailContentSource : IMailContentSource
{
    private readonly Dictionary<Guid, List<MailContent>> _messages = [];

    public List<(Guid OwnerId, string? Alias, int Max)> Reads { get; } = [];

    public FakeMailContentSource Add(Guid ownerId, params MailContent[] messages)
    {
        if (!_messages.TryGetValue(ownerId, out var list))
        {
            _messages[ownerId] = list = [];
        }

        list.AddRange(messages);
        return this;
    }

    public Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add((ownerId, connectionAlias, maxMessages));
        return Task.FromResult<IReadOnlyList<MailContent>>(
            _messages.TryGetValue(ownerId, out var list) ? list.Take(maxMessages).ToList() : []);
    }
}

/// <summary>
/// Derives a unit-length vector from a SHA-256 hash of each input, so equal text always maps to the
/// same embedding across processes without a model or network call.
/// </summary>
internal sealed class DeterministicEmbeddingGenerator(int dimensions = 8) : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            var vector = new float[dimensions];
            for (var i = 0; i < dimensions; i++)
            {
                vector[i] = hash[i % hash.Length] / 255f - 0.5f;
            }

            var length = MathF.Sqrt(vector.Sum(component => component * component));
            embeddings.Add(new Embedding<float>(vector.Select(component => component / length).ToArray()));
        }

        return Task.FromResult(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
