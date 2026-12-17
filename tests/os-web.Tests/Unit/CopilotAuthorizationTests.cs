// Asserts the evaluation-only Copilot SDK session settings Taylor OS relies on.
#pragma warning disable MCPSDK001
using System.Collections;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotAgentFactoryTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SessionsAllowNoToolsAndDenyEveryAttempt()
    {
        var state = new CopilotSessionErrors();
        var options = Factory(new FakeAuthorization()).CreateSessionOptions(Owner, Request, state, default);

        Assert.Empty(options.Tools!.AvailableTools!);
        Assert.False(options.EnableConfigDiscovery);
        Assert.False(options.Skills!.Enabled);
        Assert.False(options.Extensions!.Enabled);
        Assert.False(options.Hooks!.EnableRepositoryHooks);
        Assert.False(options.Hooks.EnableHostHooks);
        Assert.False(options.Git!.EnableHostGitOperations);
        Assert.True(options.Instructions!.SkipCustomInstructions);
        Assert.False(options.State!.EnableCrossSessionStore);
        Assert.False(options.GitHub!.TelemetryEnabled);
        Assert.Equal("Synthetic instructions.", options.SystemMessage!.Content);
        Assert.False(state.ToolAttempted);

        var hook = await options.Hooks.Handlers!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "shell" }, null!);

        Assert.Equal("deny", hook!.PermissionDecision);
        Assert.True(state.ToolAttempted);
    }

    [Fact]
    public async Task TheTokenProviderSuppliesOnlyTheOwnersOwnTokenForGitHub()
    {
        var authorization = new FakeAuthorization { Grant = new("synthetic-owner-token", Now.AddHours(8)) };
        var state = new CopilotSessionErrors();

        var result = await Factory(authorization).ProvideTokenAsync(Owner, "https://github.com", state, default);

        Assert.False(result.Cancelled);
        Assert.Equal("synthetic-owner-token", result.Token!.AccessToken);
        Assert.Equal((int)TimeSpan.FromHours(8).TotalSeconds, result.Token.ExpiresIn);
        Assert.Equal(Owner, Assert.Single(authorization.Requests));
        Assert.Same(authorization.Grant, state.Authorization);
    }

    [Theory]
    [InlineData("https://ghe.example.test")]
    [InlineData("https://github.com.example.test")]
    [InlineData("http://github.com")]
    [InlineData("")]
    public async Task OtherHostsGetNoToken(string host)
    {
        var authorization = new FakeAuthorization { Grant = new("synthetic-owner-token", Now.AddHours(8)) };
        var state = new CopilotSessionErrors();

        var result = await Factory(authorization).ProvideTokenAsync(Owner, host, state, default);

        Assert.True(result.Cancelled);
        Assert.Empty(authorization.Requests);
        Assert.IsType<GitHubAuthorizationRequiredException>(state.Translate(new InvalidOperationException()));
    }

    [Fact]
    public async Task AMissingOrShortLivedAuthorizationCancelsTheSessionInsteadOfFallingBack()
    {
        var shortLived = new FakeAuthorization { Grant = new("synthetic-owner-token", Now.AddMinutes(30)) };
        var missing = new FakeAuthorization();

        foreach (var authorization in new[] { shortLived, missing })
        {
            var state = new CopilotSessionErrors();
            var result = await Factory(authorization).ProvideTokenAsync(Owner, "github.com", state, default);

            Assert.True(result.Cancelled);
            Assert.IsType<GitHubAuthorizationRequiredException>(state.Translate(new InvalidOperationException()));
        }
    }

    [Fact]
    public async Task AgentsAreNotCreatedWithoutAnAuthorization()
    {
        await using var factory = Factory(new FakeAuthorization());

        await Assert.ThrowsAsync<GitHubAuthorizationRequiredException>(() => factory.CreateAsync(Owner, Request, default).AsTask());
    }

    [Fact]
    public void TheRuntimeGetsNoAmbientGitHubCredential()
    {
        var environment = new Hashtable
        {
            ["PATH"] = "/synthetic/bin",
            ["GH_TOKEN"] = "ambient",
            ["GITHUB_TOKEN"] = "ambient",
            ["COPILOT_GITHUB_TOKEN"] = "ambient",
            ["GH_ENTERPRISE_TOKEN"] = "ambient"
        };

        var allowed = CopilotAgentFactory.RuntimeEnvironment(environment);

        Assert.Equal(new Dictionary<string, string> { ["PATH"] = "/synthetic/bin", ["COPILOT_TELEMETRY_DISABLED"] = "true" }, allowed);
    }

    private static readonly AgentRequest Request = new("synthetic", "Synthetic instructions.");

    private static CopilotAgentFactory Factory(FakeAuthorization authorization) =>
        new(authorization, Options.Create(new CopilotOptions()), new FakeTimeProvider(Now));

    private sealed class FakeAuthorization : IGitHubAuthorizationProvider
    {
        public GitHubAuthorization? Grant { get; init; }
        public List<Guid> Requests { get; } = [];

        public ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken)
        {
            Requests.Add(ownerId);
            return Grant is { } grant ? ValueTask.FromResult(grant) : throw new GitHubAuthorizationRequiredException();
        }

        public ValueTask RejectAsync(Guid ownerId, GitHubAuthorization authorization, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}

[Trait("Category", "Unit")]
public sealed class GitHubAuthorizationProviderTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly GitHubAppRegistration App = new("Iv1.synthetic", "synthetic-secret", "https://tayos.example.test");

    [Fact]
    public async Task AFreshTokenIsUsedWithoutRefreshing()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddHours(6))));
        var client = new FakeTokenClient();

        var authorization = await Provider(store, client).GetAsync(Owner, default);

        Assert.Equal(("access-1", Now.AddHours(6)), (authorization.AccessToken, authorization.ExpiresAt));
        Assert.Empty(client.Refreshes);
    }

    [Fact]
    public async Task ANearlyExpiredTokenIsRefreshedAndSaved()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(90))));
        var client = new FakeTokenClient(new GitHubRefreshResult(GitHubRefreshStatus.Refreshed, Tokens("access-2", Now.AddHours(8))));

        var authorization = await Provider(store, client).GetAsync(Owner, default);

        Assert.Equal("access-2", authorization.AccessToken);
        Assert.Equal("refresh-access-1", Assert.Single(client.Refreshes));
        Assert.Equal("access-2", store.Current!.Tokens.AccessToken);
    }

    [Fact]
    public async Task ARejectedRefreshRequiresTheOwnerToReconnect()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(90))));
        var client = new FakeTokenClient(new GitHubRefreshResult(GitHubRefreshStatus.Rejected));

        await Assert.ThrowsAsync<GitHubAuthorizationRequiredException>(() => Provider(store, client).GetAsync(Owner, default).AsTask());

        Assert.True(store.Current!.ReconnectRequired);
    }

    [Fact]
    public async Task ARefreshThatLosesARaceUsesTheNewerGrant()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(90))));
        var newer = Grant(Tokens("access-other", Now.AddHours(8)));
        // Another refresh saved first, so GitHub rejects this now-used refresh token.
        var client = new FakeTokenClient(new GitHubRefreshResult(GitHubRefreshStatus.Rejected)) { OnRefresh = () => store.Current = newer };

        var authorization = await Provider(store, client).GetAsync(Owner, default);

        Assert.Equal("access-other", authorization.AccessToken);
        Assert.False(store.Current!.ReconnectRequired);
    }

    [Theory]
    [InlineData(90, true)]
    [InlineData(30, false)]
    public async Task WhenGitHubIsUnavailableOnlyATokenThatOutlivesASessionIsKept(int minutesLeft, bool kept)
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(minutesLeft))));
        var provider = Provider(store, new FakeTokenClient(new GitHubRefreshResult(GitHubRefreshStatus.Unavailable)));

        if (kept)
        {
            Assert.Equal("access-1", (await provider.GetAsync(Owner, default)).AccessToken);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<CopilotServiceException>(() => provider.GetAsync(Owner, default).AsTask());
            Assert.Equal(CopilotFailure.Unavailable, failure.Failure);
        }

        Assert.False(store.Current!.ReconnectRequired);
    }

    [Fact]
    public async Task AnExpiredRefreshTokenRequiresReconnectWithoutCallingGitHub()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(30)) with { RefreshTokenExpiresAtUtc = Now.AddMinutes(-1) }));
        var client = new FakeTokenClient();

        await Assert.ThrowsAsync<GitHubAuthorizationRequiredException>(() => Provider(store, client).GetAsync(Owner, default).AsTask());

        Assert.Empty(client.Refreshes);
        Assert.True(store.Current!.ReconnectRequired);
    }

    [Fact]
    public async Task MissingFlaggedOrOtherAppGrantsAreNeverUsed()
    {
        var grants = new GitHubGrant?[]
        {
            null,
            Grant(Tokens("access-1", Now.AddHours(6))) with { ReconnectRequired = true },
            Grant(Tokens("access-1", Now.AddHours(6)) with { ClientId = "Iv1.other" })
        };

        foreach (var grant in grants)
        {
            var client = new FakeTokenClient();
            var store = new FakeStore(grant);
            await Assert.ThrowsAsync<GitHubAuthorizationRequiredException>(
                () => Provider(store, client).GetAsync(Owner, default).AsTask());
            Assert.Empty(client.Refreshes);
            // Every unusable grant shows as reconnect-required on Accounts, including one from another registration.
            Assert.True(store.Current is null || store.Current.ReconnectRequired);
        }
    }

    [Fact]
    public async Task ReplicasNeverExchangeTheSameRefreshTokenConcurrently()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(90))));
        var exchanges = 0;
        var client = new FakeTokenClient(new GitHubRefreshResult(GitHubRefreshStatus.Refreshed, Tokens("access-2", Now.AddHours(8))),
            new GitHubRefreshResult(GitHubRefreshStatus.Rejected))
        {
            OnRefresh = () => Assert.Equal(1, Interlocked.Increment(ref exchanges))
        };
        client.AfterRefresh = () => Interlocked.Decrement(ref exchanges);
        // Two provider instances stand in for two web replicas; only the store lock is shared.
        var first = Provider(store, client);
        var second = Provider(store, client);
        store.Holding = async () => await Task.Yield();

        var results = await Task.WhenAll(first.GetAsync(Owner, default).AsTask(), second.GetAsync(Owner, default).AsTask());

        Assert.All(results, result => Assert.Equal("access-2", result.AccessToken));
        Assert.Single(client.Refreshes);
        Assert.False(store.Current!.ReconnectRequired);
    }

    [Fact]
    public async Task ARejectionOfTheOldTokenDoesNotFlagARefreshedGrant()
    {
        var store = new FakeStore(Grant(Tokens("access-1", Now.AddMinutes(90))));
        var provider = Provider(store, new FakeTokenClient(
            new GitHubRefreshResult(GitHubRefreshStatus.Refreshed, Tokens("access-2", Now.AddHours(8)))));
        var stale = store.Current!;

        await provider.GetAsync(Owner, default);
        await store.MarkReconnectRequiredAsync(Owner, stale.Revision, default);

        Assert.NotEqual(stale.Revision, store.Current!.Revision);
        Assert.False(store.Current.ReconnectRequired);
    }

    [Fact]
    public async Task ARejectedTokenFlagsOnlyTheGrantItCameFrom()
    {
        var store = new FakeStore(Grant(Tokens("access-2", Now.AddHours(6))));
        var provider = Provider(store, new FakeTokenClient());

        await provider.RejectAsync(Owner, new GitHubAuthorization("access-1", Now.AddHours(6)), default);
        Assert.False(store.Current!.ReconnectRequired);

        await provider.RejectAsync(Owner, new GitHubAuthorization("access-2", Now.AddHours(6)), default);
        Assert.True(store.Current!.ReconnectRequired);
    }

    [Theory]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"bearer","expires_in":28800,"refresh_token_expires_in":15897600}""", true)]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"bearer","expires_in":"28800","refresh_token_expires_in":"15897600"}""", true)]
    [InlineData("""{"access_token":"a","token_type":"bearer","scope":""}""", false)]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"bearer","expires_in":0,"refresh_token_expires_in":1}""", false)]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"mac","expires_in":1,"refresh_token_expires_in":1}""", false)]
    [InlineData("""{"error":"bad_refresh_token","access_token":"a","refresh_token":"r","token_type":"bearer","expires_in":1,"refresh_token_expires_in":1}""", false)]
    [InlineData("""{"access_token":"a b","refresh_token":"r","token_type":"bearer","expires_in":1,"refresh_token_expires_in":1}""", false)]
    [InlineData("[]", false)]
    public void OnlyExpiringUserTokensAreAccepted(string json, bool accepted)
    {
        using var document = JsonDocument.Parse(json);

        var tokens = GitHubTokenResponse.Parse(document.RootElement, App.ClientId, Now);

        Assert.Equal(accepted, tokens is not null);
        if (tokens is not null)
        {
            Assert.Equal((Now.AddHours(8), App.ClientId), (tokens.AccessTokenExpiresAtUtc, tokens.ClientId));
        }
    }

    [Fact]
    public void SettingsRequireTheClientSecretAndAnHttpsOrigin()
    {
        Assert.Null(Settings([]).Registration);
        Assert.Contains("GITHUB_APP_CLIENT_SECRET", Assert.Single(Settings(new()
        {
            ["GITHUB_APP_CLIENT_ID"] = "Iv1.synthetic",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://tayos.example.test"
        }).Diagnostics));

        var configured = Settings(new()
        {
            ["GITHUB_APP_CLIENT_ID"] = "Iv1.synthetic",
            ["GITHUB_APP_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://tayos.example.test"
        });
        Assert.Equal("Iv1.synthetic", configured.Registration!.ClientId);
        Assert.DoesNotContain("synthetic-secret", configured.Registration.ToString());
    }

    private static GitHubAppSettings Settings(Dictionary<string, string> values) =>
        new(name => values.GetValueOrDefault(name));

    private static StoredGitHubAuthorizationProvider Provider(FakeStore store, FakeTokenClient client) =>
        new(store, client, App, new FakeTimeProvider(Now), NullLogger<StoredGitHubAuthorizationProvider>.Instance);

    private static GitHubUserTokens Tokens(string access, DateTimeOffset expires) =>
        new(access, expires, $"refresh-{access}", Now.AddDays(180), App.ClientId);

    private static GitHubGrant Grant(GitHubUserTokens tokens) =>
        new(new GitHubAccount(42, "octo-test"), Guid.NewGuid(), tokens, System.Text.Encoding.UTF8.GetBytes(tokens.AccessToken), false);

    private sealed class FakeTokenClient(params GitHubRefreshResult[] results) : IGitHubTokenClient
    {
        private int _next;
        public List<string> Refreshes { get; } = [];
        public Action? OnRefresh { get; init; }
        public Action? AfterRefresh { get; set; }

        public async Task<GitHubRefreshResult> RefreshAsync(GitHubAppRegistration app, string refreshToken, CancellationToken ct)
        {
            lock (Refreshes)
            {
                Refreshes.Add(refreshToken);
            }
            OnRefresh?.Invoke();
            await Task.Yield();
            AfterRefresh?.Invoke();
            return results[Interlocked.Increment(ref _next) - 1];
        }
    }

    /// <summary>An in-memory single-owner store with the real store's revision compare-and-swap.</summary>
    private sealed class FakeStore(GitHubGrant? grant) : IGitHubAuthorizationStore
    {
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        public GitHubGrant? Current { get; set; } = grant;
        public Func<Task>? Holding { get; set; }

        /// <summary>Like the PostgreSQL advisory lock, serializes refreshes across provider instances.</summary>
        public async Task<T> WithRefreshLockAsync<T>(Guid ownerId, Func<CancellationToken, Task<T>> refresh, CancellationToken ct)
        {
            await _refreshLock.WaitAsync(ct);
            try
            {
                if (Holding is { } holding)
                {
                    await holding();
                }

                return await refresh(ct);
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        public Task<GitHubGrant?> GetGrantAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult(ownerId == Owner ? Current : null);

        public Task<GitHubGrant?> SaveRefreshedTokensAsync(Guid ownerId, GitHubGrant expected, GitHubUserTokens tokens, CancellationToken ct)
        {
            if (Current is null || Current.Revision != expected.Revision || !Current.ProtectedTokens.SequenceEqual(expected.ProtectedTokens))
            {
                return Task.FromResult<GitHubGrant?>(null);
            }

            Current = Current with
            {
                Revision = Guid.NewGuid(), Tokens = tokens, ProtectedTokens = System.Text.Encoding.UTF8.GetBytes(tokens.AccessToken)
            };
            return Task.FromResult<GitHubGrant?>(Current);
        }

        public Task MarkReconnectRequiredAsync(Guid ownerId, Guid revision, CancellationToken ct)
        {
            if (Current?.Revision == revision)
            {
                Current = Current with { ReconnectRequired = true };
            }

            return Task.CompletedTask;
        }

        public Task<GitHubAuthorizationStatus?> GetStatusAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> SaveAsync(Guid ownerId, GitHubAccount account, GitHubUserTokens tokens, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
    }
}
