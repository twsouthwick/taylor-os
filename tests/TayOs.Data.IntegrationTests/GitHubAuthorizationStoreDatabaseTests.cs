using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class GitHubAuthorizationStoreDatabaseTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task EachOwnerOnlyReadsRefreshesAndRemovesTheirOwnGrant()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, clock);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var store = new GitHubAuthorizationStore(new OwnerScopedDbContextFactory(factory), new EphemeralDataProtectionProvider(), clock);
        var tokens = new GitHubUserTokens("synthetic-access", clock.GetUtcNow().AddHours(8), "synthetic-refresh",
            clock.GetUtcNow().AddMonths(6), "Iv1.synthetic");

        Assert.Equal("connected", await store.SaveAsync(alice, new GitHubAccount(42, "alice-synthetic"), tokens, default));
        Assert.Null(await store.GetStatusAsync(bob, default));
        Assert.Null(await store.GetGrantAsync(bob, default));
        Assert.False(await store.RemoveAsync(bob, default));

        var grant = Assert.IsType<GitHubGrant>(await store.GetGrantAsync(alice, default));
        Assert.Equal(tokens, grant.Tokens);
        Assert.Equal(new GitHubAuthorizationStatus("alice-synthetic", false), await store.GetStatusAsync(alice, default));

        // Bob's refresh can't touch Alice's row even with her revision and ciphertext.
        Assert.Null(await store.SaveRefreshedTokensAsync(bob, grant, tokens with { AccessToken = "stolen" }, default));
        var rotated = tokens with { AccessToken = "synthetic-access-2", RefreshToken = "synthetic-refresh-2" };
        var refreshed = Assert.IsType<GitHubGrant>(await store.SaveRefreshedTokensAsync(alice, grant, rotated, default));
        Assert.Equal(rotated, (await store.GetGrantAsync(alice, default))!.Tokens);

        // A stale refresh (the old ciphertext) loses to the one that already rotated the tokens.
        Assert.Null(await store.SaveRefreshedTokensAsync(alice, grant, tokens with { AccessToken = "late" }, default));

        await store.MarkReconnectRequiredAsync(bob, refreshed.Revision, default);
        Assert.False((await store.GetStatusAsync(alice, default))!.ReconnectRequired);
        await store.MarkReconnectRequiredAsync(alice, refreshed.Revision, default);
        Assert.True((await store.GetStatusAsync(alice, default))!.ReconnectRequired);

        Assert.Equal("reconnected", await store.SaveAsync(alice, new GitHubAccount(42, "alice-renamed"), tokens, default));
        var reconnected = Assert.IsType<GitHubGrant>(await store.GetGrantAsync(alice, default));
        Assert.NotEqual(refreshed.Revision, reconnected.Revision);
        Assert.False(reconnected.ReconnectRequired);
        await store.MarkReconnectRequiredAsync(alice, refreshed.Revision, default);
        Assert.False((await store.GetStatusAsync(alice, default))!.ReconnectRequired);

        Assert.True(await store.RemoveAsync(alice, default));
        Assert.Null(await store.GetGrantAsync(alice, default));
    }
}
