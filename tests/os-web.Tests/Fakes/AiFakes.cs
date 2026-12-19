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

/// <summary>Returns the given agent. <paramref name="onCreate"/> can stall or fail agent start-up.</summary>
internal sealed class FakeAgentFactory(AIAgent agent, Func<CancellationToken, Task>? onCreate = null) : IAgentFactory
{
    public List<(Guid OwnerId, AgentRequest Request)> Requests { get; } = [];

    public async ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add((ownerId, request));
        if (onCreate is not null)
        {
            await onCreate(cancellationToken);
        }

        return agent;
    }
}

/// <summary>
/// Serves owner-keyed synthetic mail to Copilot jobs from <see cref="FakeMailProvider"/>, the same fake the
/// connected-account tests use. Each owner gets its own fake mailbox; reads are recorded to prove owner scoping.
/// </summary>
internal sealed class FakeMailContentSource : IMailContentSource
{
    private readonly Dictionary<Guid, ProviderAccountKey> _mailboxes = [];

    public FakeMailProvider Provider { get; } = new();

    public List<(Guid OwnerId, string? Alias, int Max)> Reads { get; } = [];

    public FakeMailContentSource Add(Guid ownerId, params MailContent[] messages)
    {
        _mailboxes.Add(ownerId, Provider.Seed(ownerId, $"synthetic-{ownerId:N}", "Synthetic mailbox",
            [.. messages.Select(message => new EmailMessage(message.Id, message.Subject, "Inbox", message.From, message.Body))]));
        return this;
    }

    public void SetFailure(Guid ownerId, AccountProviderFailure? failure) => Provider.SetFailure(_mailboxes[ownerId], failure);

    public async Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add((ownerId, connectionAlias, maxMessages));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return [];
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        return [.. messages.Take(maxMessages).Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body))];
    }

    public List<(Guid OwnerId, string Alias, string MessageId)> SingleReads { get; } = [];

    public List<(Guid OwnerId, string Alias, string MessageId, int Max)> ThreadReads { get; } = [];

    private readonly Dictionary<string, string> _threads = new(StringComparer.Ordinal);

    /// <summary>Puts the given synthetic messages in one thread; other messages are their own thread.</summary>
    public FakeMailContentSource Thread(string threadId, params string[] messageIds)
    {
        foreach (var id in messageIds)
        {
            _threads[id] = threadId;
        }

        return this;
    }

    /// <summary>Only reads the thread from the given owner's own fake mailbox, like the owner-scoped Inbox store.</summary>
    public async Task<IReadOnlyList<MailContent>?> ReadThreadAsync(Guid ownerId, string connectionAlias, string messageId,
        int maxMessages, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThreadReads.Add((ownerId, connectionAlias, messageId, maxMessages));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return null;
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        if (messages.All(message => message.Id != messageId))
        {
            return null;
        }

        var thread = _threads.GetValueOrDefault(messageId);
        return [.. messages.Where(message => message.Id == messageId || (thread is not null && _threads.GetValueOrDefault(message.Id) == thread))
            .TakeLast(maxMessages).Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body))];
    }

    /// <summary>Only finds the message in the given owner's own fake mailbox, like the owner-scoped Inbox store.</summary>
    public async Task<MailContent?> ReadMessageAsync(Guid ownerId, string connectionAlias, string messageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SingleReads.Add((ownerId, connectionAlias, messageId));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return null;
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        return messages.Where(message => message.Id == messageId)
            .Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body)).SingleOrDefault();
    }
}

/// <summary>
/// Derives a unit-length vector from a SHA-256 hash of each input, so equal text always maps to the
/// same embedding across processes without a model or network call.
/// </summary>
internal sealed class DeterministicEmbeddingGenerator(int dimensions = 8) : IEmbeddingGenerator<string, Embedding<float>>
{
    public int Dimensions { get; set; } = dimensions;
    public List<string> Inputs { get; } = [];

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            Inputs.Add(value);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            var vector = new float[Dimensions];
            for (var i = 0; i < Dimensions; i++)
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
