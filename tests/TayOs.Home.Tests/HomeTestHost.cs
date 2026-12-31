using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Home.Tests;

/// <summary>Composes <c>AddHome()</c> with an in-memory allowlist per owner and a scripted Home Assistant server.</summary>
internal sealed class HomeTestHost : IAsyncDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);

    private readonly TayOsTestHost _host = new();
    private readonly Dictionary<Guid, InMemoryHomeEntityStore> _stores = [];
    private readonly AccountProviderKind _kind = new("fake-home", "Synthetic home");

    public FakeTimeProvider Clock { get; } = new(Now);
    public InMemoryConnectedAccountState AccountStates { get; } = new();
    public FakeHomeServer Server { get; } = new();
    public InMemoryOwnerChanges Changes => _host.Changes;

    public static HomeTestHost Create()
    {
        var test = new HomeTestHost();
        test._host.With<Func<ITayOsUser, IHomeEntityStore>>(user => test.StoreOf(user.Id))
            .With<TimeProvider>(test.Clock)
            .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .With<IJobStateStore>(Substitute.For<IJobStateStore>())
            .With<IConnectedAccountState>(test.AccountStates)
            .Configure(builder => builder.AddHome());
        return test;
    }

    public InMemoryHomeEntityStore StoreOf(Guid owner)
    {
        if (!_stores.TryGetValue(owner, out var store))
            _stores[owner] = store = new();
        return store;
    }

    /// <summary>Opens an owner whose <paramref name="aliases"/> have Home read access on the scripted server.</summary>
    public async Task<Owner> OpenAsync(params string[] aliases)
    {
        var grants = new InMemoryAccountGrants();
        var user = await _host.OpenUserAsync(Guid.NewGuid(), features => features.Set<IUserAccountGrants>(grants));
        var owner = new Owner(user, grants, StoreOf(user.Id), this);
        foreach (var alias in aliases)
            owner.Connect(alias);
        return owner;
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    internal sealed class Owner(TayOsTestHost.OpenedUser user, InMemoryAccountGrants grants, InMemoryHomeEntityStore store, HomeTestHost host)
    {
        public ITayOsUser User => user;
        public IServiceProvider Services => user.Services;
        public IUserHome Home => user.Home;
        public InMemoryHomeEntityStore Store => store;

        public void Connect(string alias)
        {
            var revision = store.Connect(alias).Revision;
            var account = Substitute.For<IConnectedAccount>();
            var features = new FeatureCollection();
            features.Set<IHomeEntityCatalog>(host.Server);
            features.Set<IHomeStateReader>(host.Server);
            features.Set<IHomeAreaReader>(host.Server);
            account.Alias.Returns(alias);
            account.Provider.Returns(host._kind);
            account.DisplayName.Returns(alias);
            account.Features.Returns(features);
            grants.Set(alias, revision, account);
            user.Features.SetKeyed<IConnectedAccount>(alias, account);
            host.AccountStates.Set(new()
            {
                OwnerId = user.Id, Alias = alias, DisplayName = alias, Revision = revision, AccessIds = [HomeAccountAccess.ReadId],
            });
        }

        public void Revoke(string alias) => grants.Remove(alias);

        /// <summary>Keeps the grant but leaves its provider unregistered, as removing it from configuration does.</summary>
        public void RemoveProvider(string alias) =>
            grants.Set(alias, store.ReadAccountsAsync(default).Result.Single(account => account.Alias == alias).Revision, null);

        /// <summary>Admits a Home refresh request on the owner's queue, as the scheduler or the owner submits it.</summary>
        public async Task AdmitAsync(string alias, bool scheduled)
        {
            var policy = user.Services.GetServices<IJobAdmissionPolicy>().Single(policy => policy.Kind == HomeJobKinds.Refresh);
            var options = new DbContextOptionsBuilder()
                .UseInMemoryDatabase($"home-queue-{Guid.NewGuid():N}")
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            await using var db = new OwnerContext(options, user.Id);
            await policy.AdmitAsync(user, new("refresh", "Home", scheduled ? "Scheduled Home refresh" : "Refresh home devices: house",
                Kind: HomeJobKinds.Refresh, ConnectionAlias: alias), db, default);
        }

        /// <summary>Runs a Home refresh as the owner's job on <paramref name="alias"/>.</summary>
        public async Task<JobOutcome> RefreshAsync(string alias, Guid? jobId = null)
        {
            var registration = user.Services.GetServices<JobRegistration>().Single(job => job.Kind == HomeJobKinds.Refresh);
            var payload = JsonSerializer.Serialize(new DashboardJobPayload("Home", "Refresh home devices", null));
            var id = jobId ?? Guid.NewGuid();
            var attempt = new Attempt(new(id, Guid.NewGuid(), HomeJobKinds.Refresh, 1, alias, new(user.Id, id, Guid.NewGuid())), user,
                registration.Connection);
            return await registration.RunAsync(user.Services.GetRequiredService<IJobHandlerResolver>(), payload, attempt, default);
        }
    }

    private sealed class OwnerContext : TayOsDbContextBase
    {
        public OwnerContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OwnerRow>().ToTable(PlatformTables.Owners).HasKey(owner => owner.Id);
            MapPlatformTables(modelBuilder);
        }

        public override Task LockOwnerAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class OwnerRow
    {
        public Guid Id { get; set; }
    }

    private sealed class Attempt(JobInfo job, ITayOsUser user, JobConnection connection)
        : JobContext(job, user, connection, 0, 0, null)
    {
        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Task.FromResult(true);

        protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }
}

/// <summary>A scripted server: entities are described and read from <see cref="Entities"/> and <see cref="Readings"/>.</summary>
internal sealed class FakeHomeServer : IHomeEntityCatalog, IHomeStateReader, IHomeAreaReader
{
    public Dictionary<string, string> Areas { get; } = new(StringComparer.Ordinal);
    public Exception? AreaFailure { get; set; }
    public List<IReadOnlyCollection<string>> AreaLookups { get; } = [];

    public List<HomeEntityInfo> Entities { get; } = [];
    public Dictionary<string, HomeEntityReading> Readings { get; } = new(StringComparer.Ordinal);
    public Exception? Failure { get; set; }
    public List<string> Reads { get; } = [];
    public Func<string, CancellationToken, Task>? BeforeReadAsync { get; set; }

    public Task<IReadOnlyList<HomeEntityInfo>> SearchAsync(string query, int limit, CancellationToken ct) => Failure is { } failure
        ? Task.FromException<IReadOnlyList<HomeEntityInfo>>(failure)
        : Task.FromResult<IReadOnlyList<HomeEntityInfo>>([.. Entities.Where(entity =>
            entity.EntityId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || entity.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit)]);

    public Task<HomeEntityInfo?> FindAsync(string entityId, CancellationToken ct) => Failure is { } failure
        ? Task.FromException<HomeEntityInfo?>(failure)
        : Task.FromResult(Entities.SingleOrDefault(entity => entity.EntityId == entityId));

    public Task<IReadOnlyDictionary<string, string>> ReadAreasAsync(IReadOnlyCollection<string> entityIds, CancellationToken ct)
    {
        AreaLookups.Add(entityIds);
        return AreaFailure is { } failure
            ? Task.FromException<IReadOnlyDictionary<string, string>>(failure)
            : Task.FromResult<IReadOnlyDictionary<string, string>>(entityIds.Where(Areas.ContainsKey)
                .ToDictionary(id => id, id => Areas[id], StringComparer.Ordinal));
    }

    public async Task<HomeEntityReading> ReadAsync(string entityId, CancellationToken ct)
    {
        Reads.Add(entityId);
        if (BeforeReadAsync is { } beforeRead)
            await beforeRead(entityId, ct);
        if (Failure is { } failure)
            throw failure;
        return Readings.GetValueOrDefault(entityId, HomeEntityReading.Unavailable);
    }
}
