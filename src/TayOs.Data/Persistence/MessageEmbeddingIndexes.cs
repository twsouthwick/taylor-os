namespace TayOs.Data;

/// <summary>Schema that the EF model can't express. A regenerated <c>InitialCreate</c> must apply it again.</summary>
internal static class MessageEmbeddingIndexes
{
    internal const string Hnsw1536Name = "IX_message_embeddings_vector_1536_hnsw";

    // pgvector requires a fixed dimension for an ANN index. Other model dimensions remain valid in the unbounded
    // column and use exact search until an index for them is added.
    internal const string CreateHnsw1536 = $"""
        CREATE INDEX "{Hnsw1536Name}"
        ON message_embeddings USING hnsw (("Vector"::vector(1536)) vector_cosine_ops)
        WHERE "Dimensions" = 1536
        """;
}
