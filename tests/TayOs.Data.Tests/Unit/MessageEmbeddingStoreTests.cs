using Microsoft.AspNetCore.DataProtection;
using Pgvector;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free <see cref="MessageEmbeddingStore"/> contracts. Similarity search, stale-content checks under the lease
/// and deletion with messages and accounts are covered against PostgreSQL in <c>TayOs.Data.IntegrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MessageEmbeddingStoreTests
{
    private static readonly EmbeddingMessage Pending = new("a", 1, "a@example.test", "Subject", null, "");

    [Theory]
    [InlineData(1, "model", 2, 2, false)]
    [InlineData(2, "model", 2, 2, true)]
    [InlineData(1, "other-model", 2, 2, true)]
    [InlineData(1, "model", 3, 2, true)]
    [InlineData(1, "model", null, 2, true)]
    public void AMessageIsEmbeddedAgainOnlyWhenItsContentModelOrDimensionsChange(int contentVersion, string model,
        int? configuredDimensions, int storedDimensions, bool expected)
    {
        var stored = new MessageEmbedding
        {
            ProviderMessageId = "a", ContentVersion = 1, Model = "model", Dimensions = storedDimensions,
            Vector = new Vector(new float[storedDimensions])
        };

        Assert.Equal(expected, MessageEmbeddingStore.NeedsEmbedding(stored, contentVersion, model, configuredDimensions));
        Assert.True(MessageEmbeddingStore.NeedsEmbedding(null, contentVersion, model, configuredDimensions));
    }

    public static TheoryData<float[], int?> InvalidVectors => new()
    {
        { [], null },
        { new float[2001], null },
        { [1, float.NaN], null },
        { [1, float.PositiveInfinity], null },
        { [1, 0], 3 }
    };

    [Theory]
    [MemberData(nameof(InvalidVectors))]
    public async Task InvalidVectorsAreRejectedBeforeTheDatabaseIsOpened(float[] vector, int? dimensions)
    {
        var database = new UnusedDbContextFactory();
        var store = Store(database);

        Assert.Throws<InvalidOperationException>(() => MessageEmbeddingStore.ValidateVectors(1, [vector], dimensions));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SavePageAsync(Lease(), "personal", "model", dimensions,
            [Pending], [vector], default));
        Assert.Equal(0, database.Attempts);
    }

    [Fact]
    public async Task AVectorCountThatDoesNotMatchThePageIsRejectedBeforeTheDatabaseIsOpened()
    {
        var database = new UnusedDbContextFactory();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Store(database).SavePageAsync(Lease(), "personal", "model", null,
            [Pending, Pending with { ProviderMessageId = "b" }], [new float[] { 1, 0 }], default));
        Assert.Equal(0, database.Attempts);
    }

    [Fact]
    public void ValidVectorsAreCopiedInPageOrder()
    {
        var vectors = MessageEmbeddingStore.ValidateVectors(2, [new float[] { 1, 0 }, new float[] { 0, 1 }], 2);

        Assert.Equal([[1f, 0f], [0f, 1f]], vectors);
    }

    private static MessageEmbeddingStore Store(UnusedDbContextFactory database) =>
        new(new UserDbContextFactory(new DataTestCurrentUser(Guid.NewGuid()), new OwnerDatabase(database)),  new ProtectedCache(new EphemeralDataProtectionProvider()));

    private static JobLease Lease() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
}
