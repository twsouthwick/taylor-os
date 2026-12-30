using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's readable Inbox messages and their saved semantic vectors, for testing what the index job embeds. Adding a
/// message again changes its content version, as a sync would. Set <see cref="LeaseLost"/> to refuse saves as the store does
/// when the job lost its lease. Vector storage, the HNSW index and similarity SQL stay on PostgreSQL.
/// </summary>
public sealed class InMemoryMessageEmbeddings : IMessageEmbeddingStore
{
    private readonly Dictionary<(string Alias, string Id), EmbeddingMessage> _messages = [];
    private readonly Dictionary<(string Alias, string Id), (string Model, float[] Vector, int ContentVersion)> _vectors = [];
    private readonly Lock _gate = new();

    /// <summary>How many messages one page reads.</summary>
    public int PageSize { get; init; } = 32;

    /// <summary>When true, saves throw <see cref="OperationCanceledException"/> and save nothing.</summary>
    public bool LeaseLost { get; set; }

    /// <summary>Adds or changes one synced message. A change increments its content version.</summary>
    public void Add(string alias, string messageId, string sender, string subject, string preview)
    {
        lock (_gate)
        {
            var version = _messages.TryGetValue((alias, messageId), out var existing) ? existing.ContentVersion + 1 : 1;
            _messages[(alias, messageId)] = new(messageId, version, sender, subject, preview, preview);
        }
    }

    /// <summary>Saves a vector for the message's current content, as an earlier index run with <paramref name="model"/> would.</summary>
    public void SetVector(string alias, string messageId, string model, float[] vector)
    {
        lock (_gate)
            _vectors[(alias, messageId)] = (model, vector, _messages[(alias, messageId)].ContentVersion);
    }

    /// <summary>The saved vectors on <paramref name="alias"/> by message id.</summary>
    public IReadOnlyDictionary<string, (string Model, float[] Vector, int ContentVersion)> Vectors(string alias)
    {
        lock (_gate)
            return _vectors.Where(pair => pair.Key.Alias == alias).ToDictionary(pair => pair.Key.Id, pair => pair.Value, StringComparer.Ordinal);
    }

    public Task<EmbeddingPage?> ReadPageAsync(string alias, string? after, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var page = _messages.Where(pair => pair.Key.Alias == alias
                    && (after is null || string.CompareOrdinal(pair.Key.Id, after) > 0))
                .OrderBy(pair => pair.Key.Id, StringComparer.Ordinal).Take(PageSize)
                .Select(pair => pair.Value with
                {
                    Stored = _vectors.TryGetValue(pair.Key, out var saved)
                        ? new StoredEmbedding(saved.Model, saved.Vector.Length, saved.ContentVersion) : null
                })
                .ToArray();
            return Task.FromResult(page.Length == 0 ? null : new EmbeddingPage(page[^1].ProviderMessageId, page));
        }
    }

    public Task<int> SavePageAsync(MailJobLease lease, string alias, string model, IReadOnlyList<EmbeddingMessage> messages,
        IReadOnlyList<float[]> vectors, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (vectors.Count != messages.Count)
            throw new InvalidOperationException("Embedding generator returned an unexpected number of vectors.");
        lock (_gate)
        {
            if (LeaseLost)
                throw new OperationCanceledException("Embedding job lost its lease or was cancelled.");
            var count = 0;
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                if (!_messages.TryGetValue((alias, message.ProviderMessageId), out var current)
                    || current.ContentVersion != message.ContentVersion)
                    continue;
                _vectors[(alias, message.ProviderMessageId)] = (model, vectors[i], message.ContentVersion);
                count++;
            }
            return Task.FromResult(count);
        }
    }
}
