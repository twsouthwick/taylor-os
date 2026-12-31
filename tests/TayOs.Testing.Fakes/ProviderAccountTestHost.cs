using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>Creates grants with the registered provider's store over isolated, owner-bound test data.</summary>
public sealed class ProviderAccountTestHost : IAsyncDisposable
{
    private readonly TayOsTestHost _host = new();

    public ProviderAccountTestHost(Action<ITayOsBuilder> configure)
    {
        _host.With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .With<IUserProviders>(new EnabledProviders())
            .With<IJobLifecycleStore>(new UnexpectedJobLifecycle())
            .Configure(tayOs =>
            {
                configure(tayOs);
                tayOs.Builder.Services.TryAddSingleton(TimeProvider.System);
            });
    }

    public IServiceProvider Services => _host.Services;

    public Task<TayOsTestHost.OpenedUser> OpenUserAsync(CancellationToken ct = default)
    {
        var owner = Guid.NewGuid();
        var data = new AccountData(owner, Services.GetServices<IDbModelBuilderPlugin>());
        return _host.OpenUserAsync(owner, features => features.Set<IUserData>(data), ct);
    }

    /// <summary>
    /// The provider's own row for a new delegated grant for <paramref name="providerAccountId"/>, saved with the store
    /// that <paramref name="configure"/> registers. Synthetic tokens; for synchronous test helpers.
    /// </summary>
    public static object DelegatedRow(Action<ITayOsBuilder> configure, string providerId, string providerAccountId) =>
        Task.Run(async () =>
        {
            await using var host = new ProviderAccountTestHost(configure);
            var grant = await host.SaveGrantAsync(providerId, new ProviderAccount(providerAccountId, "Synthetic"),
                MailAccountAccess.Read);
            return grant.ProviderRow ?? throw new InvalidOperationException("The saved test grant has no provider row.");
        }).GetAwaiter().GetResult();

    /// <summary>Saves a new delegated grant with synthetic tokens through the registered provider's store.</summary>
    public async Task<AccountGrant> SaveGrantAsync(string providerId, ProviderAccount profile, ConnectedAccountAccess access,
        CancellationToken ct = default)
    {
        var user = await OpenUserAsync(ct);
        var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", DateTimeOffset.MaxValue, "synthetic-client");
        var saved = await user.AccountStore(providerId).SaveGrantAsync(null, profile, tokens, ct, access);
        return await ReadSavedAsync(user, providerId, saved, ct);
    }

    /// <summary>
    /// Binds a new credential grant to a scripted, already authenticated client. Like the host, provider links see
    /// <paramref name="socket"/> only while they run.
    /// </summary>
    public async Task<IConnectedAccount> BindCredentialAsync(string providerId, ProviderAccount profile,
        ServerAccountCredential credential, HttpClient client, ConnectedAccountAccess access, bool matchingProvider = true,
        ICredentialSocketConnector? socket = null, CancellationToken ct = default)
    {
        var user = await OpenUserAsync(ct);
        var saved = await user.CredentialAccountStore(providerId).SaveCredentialAsync(null, profile, credential, access, ct);
        var grant = await ReadSavedAsync(user, providerId, saved, ct);
        var provider = user.Services.GetRequiredKeyedService<IAccountProvider>(providerId);
        var chain = user.Services.GetRequiredService<IFeatureChain<IAccountFeatureContext>>();
        var features = user.Services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();
        features.Set(new AccountAccess(grant.Access));
        var account = new Account(grant, provider.Kind, features);
        var context = new CredentialContext(user.Services, account,
            matchingProvider ? grant : grant with { ProviderRow = new OtherCredentialRow() }, client);
        features.Set(socket);
        try
        {
            await chain.AddFeaturesAsync(context, ct);
        }
        finally
        {
            features.Set<ICredentialSocketConnector>(null);
        }
        return account;
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private sealed class EnabledProviders : IUserProviders
    {
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(true);
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<AccountGrant> ReadSavedAsync(ITayOsUser user, string providerId, ConnectedAccountSave saved,
        CancellationToken ct)
    {
        if (saved is not { Outcome: "connected", Alias: { } alias })
            throw new InvalidOperationException($"The test grant could not be saved ({saved.Outcome}).");
        return await user.AccountStore(providerId).GetGrantAsync(alias, ct)
            ?? throw new InvalidOperationException("The saved test grant could not be read.");
    }

    private sealed class AccountData(Guid owner, IEnumerable<IDbModelBuilderPlugin> plugins) : IUserData
    {
        private readonly DbContextOptions _options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase("provider-accounts", new InMemoryDatabaseRoot())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseModelPlugins(plugins)
            .Options;

        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<TayOsDbContextBase>(new AccountContext(_options, owner));
        }
    }

    private sealed class AccountContext : TayOsDbContextBase
    {
        public AccountContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder) => MapPlatformTables(modelBuilder);

        public override Task LockOwnerAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class UnexpectedJobLifecycle : IJobLifecycleStore
    {
        public Task OnAccountReconnectedAsync(TayOsDbContextBase db, string alias, IEnumerable<JobRegistration> registrations,
            CancellationToken ct) => throw new NotSupportedException("The provider fixture only saves new grants.");

        public Task PruneAsync(TayOsDbContextBase db, DateTimeOffset jobCutoff, CancellationToken ct) =>
            throw new NotSupportedException("The provider fixture does not store jobs.");
    }

    private sealed class Account(AccountGrant grant, AccountProviderKind provider, IFeatureCollection features) : IConnectedAccount
    {
        public string Alias => grant.ConnectionId;
        public AccountProviderKind Provider => provider;
        public string DisplayName => grant.DisplayName ?? Alias;
        public IFeatureCollection Features => features;
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class OtherCredentialRow : CredentialAccountRow;

    private sealed class CredentialContext(IServiceProvider services, IConnectedAccount account, AccountGrant grant,
        HttpClient client) : IAccountFeatureContext
    {
        public IConnectedAccount Host => account;
        public IServiceProvider Services => services;
        public ConnectedAccountAccess Access => grant.Access;
        public Guid Revision => grant.Revision;
        public IAccessTokenSource Tokens => throw new InvalidOperationException("Credential accounts do not use OAuth.");
        public HttpClient Http => client;
        public bool IsCurrentClient => true;
        public bool Allows(Type feature) => services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value.Requests
            .Any(request => request.Provider == grant.Provider && Access.Contains(request.Access) && request.Features.Contains(feature));
        public TRow? ProviderRow<TRow>() where TRow : class =>
            grant.ProviderRow is { } row && row.GetType() == typeof(TRow) ? (TRow)row : null;
    }
}
