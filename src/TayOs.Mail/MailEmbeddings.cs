using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace TayOs.Mail;

/// <summary>The embedding model and dimensions the semantic Inbox index uses, and the similarity cleanup applies.</summary>
internal sealed record MailEmbeddingSettings(string Model, int? Dimensions, double SimilarityThreshold)
{
    public SemanticCleanupOptions Cleanup => new(Model, SimilarityThreshold);
}

/// <summary>
/// The semantic Inbox index is on when the host registers an <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>. Its
/// metadata names the model and dimensions; <c>EMBEDDINGS_SIMILARITY_THRESHOLD</c> sets the cleanup similarity.
/// </summary>
internal sealed class MailEmbeddings
{
    /// <summary>The cosine similarity at or above which cleanup groups or protects mail as similar in meaning.</summary>
    public const double DefaultSimilarityThreshold = 0.85;

    public MailEmbeddings(IServiceProvider services, IConfiguration configuration)
    {
        Generator = services.GetService<IEmbeddingGenerator<string, Embedding<float>>>();
        if (Generator?.GetService<EmbeddingGeneratorMetadata>() is not { DefaultModelId: { Length: > 0 } model } metadata)
        {
            return;
        }

        var threshold = double.TryParse(configuration["EMBEDDINGS_SIMILARITY_THRESHOLD"], NumberStyles.Float,
            CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 1 ? parsed : DefaultSimilarityThreshold;
        Settings = new(model, metadata.DefaultModelDimensions, threshold);
    }

    public IEmbeddingGenerator<string, Embedding<float>>? Generator { get; }

    /// <summary>Null when the host has no embedding generator, so cleanup uses exact patterns only.</summary>
    public MailEmbeddingSettings? Settings { get; }
}

internal static class MailEmbeddingsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailEmbeddings()
        {
            builder.Builder.Services.TryAddSingleton<MailEmbeddings>();
            builder.Builder.Services.TryAddScoped<IMessageEmbeddingStore, MessageEmbeddingStore>();
            builder.Builder.Services.TryAddScoped<IMessageSimilarity, MessageSimilarity>();
            builder.Builder.Services.AddJob<DashboardJobPayload, EmbedMessagesJobHandler>(MailJobKinds.EmbedMessages, replaySafe: true);
            return builder;
        }
    }
}
