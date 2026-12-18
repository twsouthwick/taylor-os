using Microsoft.EntityFrameworkCore;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDataTest;

namespace TayOs.Tests;

/// <summary>
/// <see cref="MessageEmbeddingStore"/> behavior that needs PostgreSQL and pgvector: similarity search, owner and mailbox
/// isolation, stale-content checks under the job lease, and deletion with messages and accounts.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageEmbeddingStoreDatabaseTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task VectorsFollowContentAndAreDeletedWithMessagesAndAccounts()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var otherAlias = await test.ConnectAsync(test.OtherOwnerId, "google", "bob-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Invoice"), Message("b", "Invoice copy"));
        await test.SeedAsync(test.OtherOwnerId, otherAlias, Message("a", "Private"));

        Assert.Equal(2, await EmbedAsync(test, test.OwnerId, alias, "model-1", 8));
        Assert.Equal(1, await EmbedAsync(test, test.OtherOwnerId, otherAlias, "model-1", 8));
        Assert.Equal(0, await EmbedAsync(test, test.OwnerId, alias, "model-1", 8));
        Assert.Equal(["b"], await test.Embeddings.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Empty(await test.Embeddings.FindSimilarAsync(test.OwnerId, otherAlias, "a", 10, default));
        Assert.Empty(await test.Embeddings.FindSimilarAsync(test.OtherOwnerId, alias, "a", 10, default));
        var similar = Assert.Single(await test.Embeddings.FindSimilarMessagesAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Equal(("b", "Invoice copy"), (similar.MessageId, similar.Subject));
        Assert.InRange(similar.Similarity, 0, 1);
        Assert.Empty(await test.Embeddings.FindSimilarMessagesAsync(test.OtherOwnerId, alias, "a", 10, default));

        // A new model or size replaces every vector; the indexed 1536-dimension path searches only matching vectors.
        Assert.Equal(2, await EmbedAsync(test, test.OwnerId, alias, "model-2", 1536));
        Assert.Equal(["b"], await test.Embeddings.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.All(await ReadAsync(test, test.OwnerId), e => Assert.Equal(("model-2", 1536, 0), (e.Model, e.Dimensions, e.ContentVersion)));

        // Only changed content is embedded again.
        await test.ApplyAsync(test.OwnerId, alias, new([Message("a", "Revised invoice")], [], false, "cursor-2", false));
        // Until it's embedded again, a's old vector neither searches nor matches.
        Assert.Empty(await test.Embeddings.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Empty(await test.Embeddings.FindSimilarAsync(test.OwnerId, alias, "b", 10, default));
        Assert.Empty(await test.Embeddings.FindSimilarMessagesAsync(test.OwnerId, alias, "b", 10, default));
        Assert.Equal(1, await EmbedAsync(test, test.OwnerId, alias, "model-2", 1536));
        Assert.Equal(1, (await ReadAsync(test, test.OwnerId)).Single(e => e.ProviderMessageId == "a").ContentVersion);

        await test.ApplyAsync(test.OwnerId, alias, new([], ["b"], false, "cursor-3", false));
        Assert.Equal(["a"], (await ReadAsync(test, test.OwnerId)).Select(e => e.ProviderMessageId));

        await test.Accounts.RemoveAsync(test.OwnerId, alias, default);
        Assert.Empty(await ReadAsync(test, test.OwnerId));
        Assert.Empty(await test.Embeddings.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Single(await ReadAsync(test, test.OtherOwnerId));
    }

    [PostgresFact]
    public async Task VectorsAreSavedOnlyForUnchangedContentUnderAHeldLease()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Invoice"));
        var page = (await test.Embeddings.ReadPageAsync(test.OwnerId, alias, null, "model", 2, default))!;
        var pending = Assert.Single(page.Pending);
        Assert.Equal("Preview of Invoice", pending.Preview);
        ReadOnlyMemory<float>[] vectors = [new float[] { 1, 0 }];

        // Sync changed the message while the embedding service ran.
        await test.ApplyAsync(test.OwnerId, alias, new([Message("a", "Invoice revised")], [], false, "cursor-2", false));
        Assert.Equal(0, await test.WithLeaseAsync(test.OwnerId, alias, (_, lease) =>
            test.Embeddings.SavePageAsync(lease, alias, "model", 2, page.Pending, vectors, default)));

        var current = (await test.Embeddings.ReadPageAsync(test.OwnerId, alias, null, "model", 2, default))!.Pending;
        var (job, lease) = await test.ClaimAsync(test.OwnerId, alias);
        Assert.True(await test.Queue.CancelAsync(test.OwnerId, job.Id, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Embeddings.SavePageAsync(lease, alias, "model", 2, current, vectors, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Embeddings.SavePageAsync(lease with { Token = Guid.NewGuid() }, alias, "model", 2, current, vectors, default));
        // A lease from another owner can't write this owner's vectors.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Embeddings.SavePageAsync(lease with { OwnerId = test.OtherOwnerId }, alias, "model", 2, current, vectors, default));
        Assert.Empty(await ReadAsync(test, test.OwnerId));
    }

    private static Task<int> EmbedAsync(InboxDataTest test, Guid ownerId, string alias, string model, int dimensions) =>
        test.WithLeaseAsync(ownerId, alias, async (_, lease) =>
        {
            var count = 0;
            string? after = null;
            while (await test.Embeddings.ReadPageAsync(ownerId, alias, after, model, dimensions, default) is { } page)
            {
                after = page.LastMessageId;
                var vectors = page.Pending.Select(m => (ReadOnlyMemory<float>)Vector(m.Subject, dimensions)).ToArray();
                count += await test.Embeddings.SavePageAsync(lease, alias, model, dimensions, page.Pending, vectors, default);
            }
            return count;
        });

    private static float[] Vector(string text, int dimensions)
    {
        var vector = new float[dimensions];
        vector[0] = 1;
        vector[1 + (text.Length % (dimensions - 1))] = 0.5f;
        return vector;
    }

    private static async Task<List<TayOs.Data.MessageEmbedding>> ReadAsync(InboxDataTest test, Guid ownerId)
    {
        await using var db = await test.Scoped.CreateDbContextAsync(ownerId);
        return await db.MessageEmbeddings.AsNoTracking().OrderBy(e => e.ProviderMessageId).ToListAsync();
    }
}
