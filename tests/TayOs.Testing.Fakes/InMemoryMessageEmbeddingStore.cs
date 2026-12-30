using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>Pages one owner's synthetic messages and records validated vectors, without simulating PostgreSQL fences.</summary>
public sealed class InMemoryMessageEmbeddingStore(Guid owner)
    : IMessageEmbeddingStore
{
    private readonly Dictionary<(string Alias, string Id), EmbeddingMessage> _messages = [];
    private readonly Dictionary<(string Alias, string Id), float[]> _vectors = [];

    public IReadOnlyDictionary<(string Alias, string Id), float[]> Vectors => _vectors;

    public void Put(string alias, params EmbeddingMessage[] messages)
    {
        foreach (var message in messages)
            _messages[(alias, message.ProviderMessageId)] = message;
    }

    public Task<IReadOnlyList<EmbeddingMessage>> ReadPageAsync(string alias, string? after, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<EmbeddingMessage>>(_messages
            .Where(entry => entry.Key.Alias == alias && string.CompareOrdinal(entry.Key.Id, after) > 0)
            .OrderBy(entry => entry.Key.Id, StringComparer.Ordinal).Take(32).Select(entry => entry.Value).ToArray());
    }

    public Task<int> SavePageAsync(MessageProcessingLease lease, string alias, string model,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<float[]> vectors, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (lease.OwnerId != owner)
            throw new InvalidOperationException("The job belongs to another owner.");

        for (var i = 0; i < pending.Count; i++)
        {
            var message = pending[i];
            var vector = vectors[i];
            var key = (alias, message.ProviderMessageId);
            _vectors[key] = vector;
            _messages[key] = message with { Indexed = new(message.ContentVersion, model, vector.Length) };
        }
        return Task.FromResult(pending.Count);
    }
}
