using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DelegatedAccessTokensTests
{
    private static readonly AccountProviderRegistration Registration = new(
        new AccountProviderKind("synthetic-provider", "Test provider"),
        "synthetic-client", "synthetic-secret", "https://provider.invalid/authorize",
        "https://provider.invalid/token", "https://provider.invalid/userinfo", [], new Dictionary<string, string>());

    private static readonly ConnectedAccountSettings Settings = new(
        [new(Registration.Kind, _ => AccountProviderConfiguration.Valid(Registration))],
        key => key == "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" ? "https://tayos.example.test" : null);

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task ARejectedRefreshUsesTokensSavedByTheWinningAttempt()
    {
        // Arrange
        var initial = InitialGrant();
        var winner = RenewedGrant(initial);
        using var client = new HttpClient();
        using var store = new RefreshStore(initial);
        var source = CreateSource(store, initial, client, (_, ct) =>
        {
            store.Grant = winner;
            return Task.FromException<DelegatedTokens>(new AccountProviderException(AccountProviderFailure.ReconnectRequired));
        });

        // Act
        var access = await source.GetAsync(default);

        // Assert
        Assert.Equal(winner.Tokens.AccessToken, access);
    }

    [Theory]
    [InlineData(false, AccountProviderFailure.ReconnectRequired)]
    [InlineData(true, AccountProviderFailure.ConnectionChanged)]
    public async Task ARejectedRefreshDoesNotUseAnUnchangedTokenOrAReplacementConnection(
        bool reconnected, AccountProviderFailure expected)
    {
        // Arrange
        var initial = InitialGrant();
        using var client = new HttpClient();
        using var store = new RefreshStore(initial);
        var source = CreateSource(store, initial, client, (_, ct) =>
        {
            if (reconnected)
                store.Grant = RenewedGrant(initial) with { Revision = Guid.NewGuid() };
            return Task.FromException<DelegatedTokens>(new AccountProviderException(AccountProviderFailure.ReconnectRequired));
        });

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => source.GetAsync(default));

        // Assert
        Assert.Equal(expected, error.Failure);
    }

    [Fact]
    public async Task AWaitingRefreshUsesTheGrantSavedBeforeItAcquiresTheLock()
    {
        // Arrange
        var initial = InitialGrant();
        var winner = RenewedGrant(initial);
        using var client = new HttpClient();
        using var store = new RefreshStore(initial);
        var response = new TaskCompletionSource<DelegatedTokens>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateSource(store, initial, client, (_, ct) => response.Task.WaitAsync(ct));
        var second = CreateSource(store, initial, client, (_, _) =>
            throw new InvalidOperationException("The waiter must not send another refresh."));

        // Act
        var accesses = await RunConcurrentRefreshesAsync();

        // Assert
        Assert.Equal([winner.Tokens.AccessToken, winner.Tokens.AccessToken], accesses);
        Assert.Equal(winner, store.Grant);

        async Task<string[]> RunConcurrentRefreshesAsync()
        {
            var refreshing = first.GetAsync(default);
            var waiting = second.GetAsync(default);
            response.SetResult(winner.Tokens);
            return await Task.WhenAll(refreshing, waiting);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALockWaitDeadlineUsesAStoredWinnerOrReportsATransientFailure(bool winnerSaved)
    {
        // Arrange
        var initial = InitialGrant();
        var winner = RenewedGrant(initial);
        using var client = new HttpClient();
        using var store = new RefreshStore(initial);
        await using var held = await store.Store.OpenTokenRefreshAsync(initial.ConnectionId, default);
        var source = CreateSource(store, initial, client, (_, _) =>
            throw new InvalidOperationException("The waiter must not send a refresh after its deadline."));

        // Act
        var (access, failure) = await WaitPastDeadlineAsync();

        // Assert
        Assert.Equal(winnerSaved ? winner.Tokens.AccessToken : null, access);
        Assert.Equal(winnerSaved ? (AccountProviderFailure?)null : AccountProviderFailure.Transient, failure);

        async Task<(string? Access, AccountProviderFailure? Failure)> WaitPastDeadlineAsync()
        {
            var waiting = source.GetAsync(default);
            if (winnerSaved)
                store.Grant = winner;
            _time.Advance(TimeSpan.FromSeconds(30));
            try
            {
                return (await waiting, null);
            }
            catch (AccountProviderException error)
            {
                return (null, error.Failure);
            }
        }
    }

    [Fact]
    public async Task AStalledProviderReleasesTheRefreshLockWhenItsDeadlineExpires()
    {
        // Arrange
        var initial = InitialGrant();
        var winner = RenewedGrant(initial);
        using var client = new HttpClient();
        using var store = new RefreshStore(initial);
        var stalled = CreateSource(store, initial, client, async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The provider must time out.");
        });
        var next = CreateSource(store, initial, client, (_, _) => Task.FromResult(winner.Tokens));

        // Act
        var (failure, access) = await RefreshAfterTimeoutAsync();

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, failure);
        Assert.Equal(winner.Tokens.AccessToken, access);

        async Task<(AccountProviderFailure, string)> RefreshAfterTimeoutAsync()
        {
            var refreshing = stalled.GetAsync(default);
            _time.Advance(TimeSpan.FromSeconds(25));
            var error = await Assert.ThrowsAsync<AccountProviderException>(() => refreshing);
            return (error.Failure, await next.GetAsync(default));
        }
    }

    [Fact]
    public async Task RotatedTokensStillCommitAfterCallerCancellationAndPastTheProviderDeadline()
    {
        // Arrange
        var initial = InitialGrant();
        var winner = RenewedGrant(initial);
        using var client = new HttpClient();
        using var caller = new CancellationTokenSource();
        using var store = new RefreshStore(initial, () => _time.Advance(TimeSpan.FromSeconds(3)));
        var source = CreateSource(store, initial, client, (_, ct) =>
        {
            _time.Advance(TimeSpan.FromSeconds(24));
            ct.ThrowIfCancellationRequested();
            caller.Cancel();
            return Task.FromResult(winner.Tokens);
        });

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetAsync(caller.Token));

        // Assert
        Assert.Equal(winner, store.Grant);
    }

    private AccountGrant InitialGrant() => new("connection", Registration.Kind.Id, "subject", Guid.NewGuid(),
        new("original-access", "original-refresh", _time.GetUtcNow().AddMinutes(-1), Registration.ClientId),
        [], default, "Test account");

    private AccountGrant RenewedGrant(AccountGrant original) => original with
    {
        Tokens = original.Tokens with
        {
            AccessToken = "rotated-access", RefreshToken = "rotated-refresh", ExpiresAtUtc = _time.GetUtcNow().AddHours(1)
        }
    };

    private DelegatedAccessTokens CreateSource(RefreshStore store, AccountGrant grant, HttpClient client,
        Func<DelegatedTokens, CancellationToken, Task<DelegatedTokens>> refresh)
    {
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(client, Registration, Arg.Any<DelegatedTokens>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => refresh(call.Arg<DelegatedTokens>(), call.Arg<CancellationToken>()));
        return new(store.Store, Settings, refresher, _time, grant, client);
    }

    private sealed class RefreshStore : IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1);
        private readonly Action? _beforeSave;

        public RefreshStore(AccountGrant grant, Action? beforeSave = null)
        {
            _beforeSave = beforeSave;
            Grant = grant;
            Store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns(_ => Grant);
            Store.OpenTokenRefreshAsync(grant.ConnectionId, Arg.Any<CancellationToken>())
                .Returns(call => AcquireAsync(call.Arg<CancellationToken>()));
        }

        public AccountGrant Grant { get; set; }
        public IProviderAccountStore Store { get; } = Substitute.For<IProviderAccountStore>();

        private async Task<IAccountTokenRefreshScope> AcquireAsync(CancellationToken ct)
        {
            await _lock.WaitAsync(ct);
            return new Scope(this);
        }

        public void Dispose() => _lock.Dispose();

        private sealed class Scope(RefreshStore store) : IAccountTokenRefreshScope
        {
            public Task<AccountGrant?> ReadGrantAsync(CancellationToken ct) => Task.FromResult<AccountGrant?>(store.Grant);

            public Task<AccountGrant?> SaveAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct)
            {
                store._beforeSave?.Invoke();
                ct.ThrowIfCancellationRequested();
                store.Grant = grant with { Tokens = tokens };
                return Task.FromResult<AccountGrant?>(store.Grant);
            }

            public ValueTask DisposeAsync()
            {
                store._lock.Release();
                return ValueTask.CompletedTask;
            }
        }
    }
}
