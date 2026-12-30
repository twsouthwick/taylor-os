using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDatabaseTest;

namespace TayOs.Tests;

/// <summary>
/// PostgreSQL vector persistence, similarity queries, and lease and content checks at vector commit.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageEmbeddingScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task FreshMailMigrationCreatesThePartialHnswIndex()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        await using var db = test.Factory.CreateDbContext();

        // Act
        var definition = await db.Database.SqlQuery<string>($"""
            SELECT indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = 'mail' AND tablename = 'message_embeddings'
                AND indexname = 'IX_message_embeddings_vector_1536_hnsw'
            """).SingleAsync();

        // Assert
        Assert.Contains("USING hnsw", definition, StringComparison.Ordinal);
        Assert.Contains("vector_cosine_ops", definition, StringComparison.Ordinal);
        Assert.Contains("""WHERE ("Dimensions" = 1536)""", definition, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task ExactSearchOrdersMatchingDimensionsAndSkipsOtherSizes()
    {
        // Arrange
        var generator = new ScriptedEmbeddings(dimensions: null)
        {
            Respond = (inputs, _) => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(inputs.Select(input =>
                new Embedding<float>(Subject(input) switch
                {
                    "Far" => new float[] { 0, 1 },
                    "Wrong size" => new float[] { 1, 0, 0 },
                    _ => new float[] { 1, 0 }
                }))))
        };
        await using var test = await CreateAsync(postgres, generator);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias,
            Message("a", "Source"), Message("b", "Far"), Message("c", "Near"), Message("d", "Wrong size"));
        Assert.Equal("4 messages indexed", await EmbedAsync(test, test.OwnerId));

        // Act
        var matches = await test.Alice.Mail.Similarity.FindSimilarMessagesAsync(alias, "a", 10, default);

        // Assert
        Assert.Equal(["c", "b"], matches.Select(match => match.MessageId));
    }

    [PostgresFact]
    public async Task SavesWholeArraysWithoutCopyingAndPersistsOnlyTheSliceForPartialArrays()
    {
        // Arrange
        float[] whole = [1, 2];
        float[] padded = [3, 4, 5, float.NaN];
        var probe = new EmbeddingSaveProbe();
        IEmbeddingGenerator<string, Embedding<float>> generator = new ScriptedEmbeddings(dimensions: 2)
        {
            Respond = (_, _) => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>([
                new(whole), new(padded.AsMemory(0, 2)), new(padded.AsMemory(1, 2))
            ]))
        };
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
        {
            services.AddSingleton(generator);
            services.AddSingleton<IInterceptor>(probe);
        });
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Whole"), Message("b", "Prefix"), Message("c", "Middle"));

        // Act
        var result = await EmbedAsync(test, test.OwnerId);

        // Assert
        Assert.Equal("3 messages indexed", result);
        Assert.Same(whole, probe.Vectors["a"]);

        await using var db = test.Factory.CreateDbContext();
        var saved = await db.Database.SqlQuery<float[]>($"""
            SELECT "Vector"::real[] AS "Value" FROM mail.message_embeddings ORDER BY "ProviderMessageId"
            """).ToListAsync();
        Assert.Equal([[1f, 2f], [3f, 4f], [4f, 5f]], saved);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJobCancelledOrWithoutItsLeaseAtTheCommitBoundaryStopsWithoutSaving(bool ownerCancelled)
    {
        // Arrange
        Guid jobId = default;
        InboxDatabaseTest? harness = null;
        var generator = new ScriptedEmbeddings
        {
            BeforeRespond = async () =>
            {
                if (ownerCancelled)
                {
                    Assert.True(await harness!.Orchestrator.CancelAsync(jobId.ToString()));
                }
                else
                {
                    await using var db = harness!.Factory.CreateDbContext();
                    await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 second' WHERE "Id" = {jobId}""");
                }
            }
        };
        await using var test = harness = await CreateAsync(postgres, generator);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, [.. Enumerable.Range(0, 40).Select(i => Message($"m{i:00}", $"Message {i}"))]);
        jobId = await QueuedEmbedAsync(test, test.OwnerId);

        var job = await test.ClaimAsync(jobId);

        // Act
        var failure = await Record.ExceptionAsync(() => test.ExecuteAsync(job));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        // The first page's commit is refused, so the second page is never sent.
        Assert.Single(generator.Calls);
        Assert.Empty(await VectorOwnersAsync(test));
    }

    [PostgresFact]
    public async Task AVectorIsSavedOnlyForTheContentThatWasEmbedded()
    {
        // Arrange
        InboxDatabaseTest? harness = null;
        var changing = false;
        var generator = new ScriptedEmbeddings();
        generator.BeforeRespond = async () =>
        {
            if (changing)
            {
                // Simulates a sync saving new content while the embedding service runs; the worker holds this
                // connection's only lease, so a real sync can't run in this single-threaded harness.
                changing = false;
                await using var db = harness!.Factory.CreateDbContext();
                await db.Database.ExecuteSqlAsync(
                    $"""UPDATE mail.inbox_messages SET "ContentVersion" = "ContentVersion" + 1 WHERE "ProviderMessageId" = 'a'""");
            }
        };
        await using var test = harness = await CreateAsync(postgres, generator);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Invoice"), Message("b", "Lunch?"));
        changing = true;

        // Act
        var result = await EmbedAsync(test, test.OwnerId);

        // Assert
        Assert.Equal("1 messages indexed", result);
        // The changed message is still pending, so the next run embeds it.
        await test.Orchestrator.QueueAsync(new TabWorkRequest("embed-again", "mail", "Index Inbox", Kind: MailJobKinds.EmbedMessages,
            ConnectionAlias: alias));
        Assert.Equal("1 messages indexed", await EmbedAsync(test, test.OwnerId));
        Assert.Equal("Invoice", Subject(generator.Inputs.Last()));
    }

    private static Task<InboxDatabaseTest> CreateAsync(PostgresFixture postgres, IEmbeddingGenerator<string, Embedding<float>> generator) =>
        InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton(generator));

    private static async Task<Guid> QueuedEmbedAsync(InboxDatabaseTest test, Guid owner)
    {
        var jobs = await test.For(owner).Jobs.GetAllAsync();
        return Guid.Parse(Assert.Single(jobs, job => job.Kind == MailJobKinds.EmbedMessages && job.Status == WorkItemStatus.Queued).Id);
    }

    private static async Task<string> EmbedAsync(InboxDatabaseTest test, Guid owner) =>
        Assert.Single((await test.RunAsync(await QueuedEmbedAsync(test, owner))).Result.Summaries).Value;

    private static async Task<List<(Guid, string)>> VectorOwnersAsync(InboxDatabaseTest test)
    {
        await using var db = test.Factory.CreateDbContext();
        return [.. (await db.Database.SqlQuery<VectorOwner>($"""SELECT "OwnerId", "MailboxAlias" FROM mail.message_embeddings""").ToListAsync())
            .Select(v => (v.OwnerId, v.MailboxAlias))];
    }

    private static string Subject(string input) => input.Split('\n')[1]["Subject: ".Length..];

    private sealed record VectorOwner(Guid OwnerId, string MailboxAlias);

    private sealed class EmbeddingSaveProbe : SaveChangesInterceptor
    {
        public Dictionary<string, float[]> Vectors { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries())
            {
                if (entry.State == EntityState.Added && entry.Metadata.GetTableName() == "message_embeddings")
                {
                    Vectors.Add(Assert.IsType<string>(entry.Property("ProviderMessageId").CurrentValue),
                        Assert.IsType<float[]>(entry.Property("Vector").CurrentValue));
                }
            }
            return new(result);
        }
    }
}
