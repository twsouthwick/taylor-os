using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPublisherStoreTests(PostgresFixture postgres)
{
    private const string Origin = "https://custom.example.test";

    [PostgresFact]
    public async Task PublishersAreOwnerScoped()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.For(owner), time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", ["https://id.example.test"]);

        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.DuplicateOrigin, await store(alice).AddAsync(entry with { Id = "custom-two" }, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(bob).AddAsync(entry, default));
        Assert.Equal(entry.NavigationOrigins, Assert.Single(await store(alice).ListAsync(default)).NavigationOrigins);

        // Another owner can't edit or remove it.
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).UpdateAsync(entry with { Name = "Renamed" }, default));
        Assert.Equal(NewsPublisherChange.Missing, await store(bob).UpdateAsync(entry with { Id = "custom-two" }, default));
        Assert.False(await store(bob).RemoveAsync("custom-two", default));

        Assert.True(await store(alice).RemoveAsync(entry.Id, default));

        Assert.Empty(await store(alice).ListAsync(default));
        Assert.False(await store(alice).RemoveAsync(entry.Id, default));
        Assert.Equal("Custom News", Assert.Single(await store(bob).ListAsync(default)).Name);
    }

    [PostgresFact]
    public async Task APublisherCanMoveToAnUnusedOriginAndTheListIsCapped()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var alice = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "alice", null, default);
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.For(owner), time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", []);
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(
            new("custom-two", "Second", "https://second.example.test", "https://second.example.test/login", []), default));

        Assert.Equal(NewsPublisherChange.DuplicateOrigin,
            await store(alice).UpdateAsync(entry with { Origin = "https://second.example.test" }, default));
        const string moved = "https://moved.example.test";
        Assert.Equal(NewsPublisherChange.Saved,
            await store(alice).UpdateAsync(entry with { Origin = moved, SignInUrl = moved + "/login" }, default));
        Assert.Contains(await store(alice).ListAsync(default), publisher => publisher.Origin == moved);

        for (var i = 3; i <= NewsPublisherStore.MaxPublishers; i++)
        {
            Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(
                new($"custom-{i}", $"Publisher {i}", $"https://p{i}.example.test", $"https://p{i}.example.test/login", []), default));
        }
        Assert.Equal(NewsPublisherChange.Limit, await store(alice).AddAsync(
            new("custom-extra", "Extra", "https://extra.example.test", "https://extra.example.test/login", []), default));
    }

    [PostgresFact]
    public async Task RemovingSignInReturnsSessionAndGatedArticlesToFeedExcerpts()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = await factory.CreateDbContextAsync())
        {
            // Build the frozen baseline only, so the rows below use the columns this change removes. The startup
            // migrator then applies everything after it.
            const string baseline = "20261220020320_InitialCreate";
            var migrations = db.GetService<IMigrationsAssembly>();
            var migration = migrations.CreateMigration(migrations.Migrations[baseline], db.Database.ProviderName!);
            var history = db.GetService<IHistoryRepository>();
            await db.Database.ExecuteSqlRawAsync(history.GetCreateScript());
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations))
            {
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            }
            await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(baseline, ProductInfo.GetVersion())));
        }
        var owner = Guid.NewGuid();
        await using (var db = await factory.CreateDbContextAsync())
        {
            const string gated = "The publisher requires sign-in or a subscription.";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO owners ("Id", "CreatedAtUtc") VALUES ({owner}, now())
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO news_entries ("OwnerId", "SubscriptionId", "Key", "ContentHash", "FeedTitle", "Title", "Excerpt",
                    "FirstSeenAtUtc", "ArticleStatus", "ArticleReason", "ArticleText", "ArticleCredentialOrigin", "ArticlePublisherId",
                    "FromPrivateFeed")
                VALUES
                    ({owner}, {Guid.Empty}, 'session', 'h', 'Feed', 'Session', 'Excerpt', now(), 1, 'Read.', 'Text', {Origin}, 'custom-one', false),
                    ({owner}, {Guid.Empty}, 'gated', 'h', 'Feed', 'Gated', NULL, now(), 3, {gated}, NULL, NULL, NULL, false),
                    ({owner}, {Guid.Empty}, 'credential', 'h', 'Feed', 'Credential', 'Excerpt', now(), 3, {NewsCredentialStore.SignInReason}, NULL, {Origin}, NULL, false),
                    ({owner}, {Guid.Empty}, 'revoked', 'h', 'Feed', 'Revoked', NULL, now(), 3, {NewsCredentialStore.RevokedReason}, NULL, {Origin}, NULL, false),
                    ({owner}, {Guid.Empty}, 'public', 'h', 'Feed', 'Public', 'Excerpt', now(), 1, 'Read.', 'Text', NULL, NULL, false)
                """);
        }
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        await using (var db = new OwnerContexts(factory).CreateDbContext(owner))
        {
            var entries = await db.NewsEntries.AsNoTracking().ToDictionaryAsync(entry => entry.Key);
            Assert.Equal((ArticleAvailability.FeedExcerptOnly, null, null),
                (entries["session"].ArticleStatus, entries["session"].ArticleText, entries["session"].ArticleCredentialOrigin));
            Assert.Equal(ArticleAvailability.Unavailable, entries["gated"].ArticleStatus);
            // Articles that expired or revoked article credentials gated also return to the excerpt.
            Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsCredentialStore.ExpiredExcerptReason, Origin),
                (entries["credential"].ArticleStatus, entries["credential"].ArticleReason, entries["credential"].ArticleCredentialOrigin));
            Assert.Equal((ArticleAvailability.Unavailable, NewsCredentialStore.RevokedExcerptReason),
                (entries["revoked"].ArticleStatus, entries["revoked"].ArticleReason));
            // A public read is unchanged.
            Assert.Equal((ArticleAvailability.FullArticle, "Text"), (entries["public"].ArticleStatus, entries["public"].ArticleText));
        }
    }
}
