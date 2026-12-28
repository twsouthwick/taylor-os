namespace TayOs.Ai;

internal sealed class UserEmbeddingGenerator(ITayOsUser user, IEmbeddingGenerator<string, Embedding<float>> inner)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    internal static IntegrationProvider Provider { get; } = new("embeddings", "Embeddings")
    {
        Description = "Search saved content by meaning, not just keywords.",
        Capabilities = [typeof(IEmbeddingGenerator<string, Embedding<float>>)],
        RequiresSetup = true
    };

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        await user.Providers.RequireEnabledAsync(Provider, cancellationToken);
        return await inner.GenerateAsync(values, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(IntegrationProvider) ? Provider
        : serviceType == typeof(EmbeddingGeneratorMetadata) ? inner.GetService(serviceType)
        : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
        // The underlying generator belongs to the service provider, not to this owner.
    }
}
