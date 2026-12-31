using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Photos.Tests;

/// <summary>Composes <c>AddPhotos()</c> with an in-memory memories store per owner and a scripted photo server.</summary>
internal sealed class PhotosTestHost : IAsyncDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);
    public static readonly DateOnly Today = new(2026, 12, 30);

    private readonly TayOsTestHost _host = new();
    private readonly Dictionary<Guid, InMemoryPhotoMemoryStore> _stores = [];
    private readonly AccountProviderKind _kind = new("fake-photos", "Synthetic photos");

    public FakeTimeProvider Clock { get; } = new(Now);
    public FakePhotoServer Server { get; } = new();
    public InMemorySharedCache Cache { get; } = new();
    public InMemoryOwnerChanges Changes => _host.Changes;

    public static PhotosTestHost Create()
    {
        var test = new PhotosTestHost();
        test._host.With<Func<ITayOsUser, IPhotoMemoryStore>>(user => test.StoreOf(user.Id))
            .With<TimeProvider>(test.Clock)
            .With<ISharedCache>(test.Cache)
            .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .With<IJobStateStore>(Substitute.For<IJobStateStore>())
            .Configure(builder => builder.AddPhotos());
        return test;
    }

    public InMemoryPhotoMemoryStore StoreOf(Guid owner)
    {
        if (!_stores.TryGetValue(owner, out var store))
            _stores[owner] = store = new();
        return store;
    }

    /// <summary>Opens an owner whose <paramref name="aliases"/> have Photos read access on the scripted server.</summary>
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

    internal sealed class Owner(TayOsTestHost.OpenedUser user, InMemoryAccountGrants grants, InMemoryPhotoMemoryStore store, PhotosTestHost host)
    {
        public ITayOsUser User => user;
        public IServiceProvider Services => user.Services;
        public InMemoryPhotoMemoryStore Store => store;

        public void Connect(string alias)
        {
            var revision = store.Connect(alias).Revision;
            var features = new FeatureCollection();
            features.Set<IPhotoMemoriesFeature>(host.Server);
            features.Set<IPhotoLibraryFeature>(host.Server);
            Bind(alias, revision, features);
        }

        /// <summary>Reconnects the account, which gives its grant a new revision.</summary>
        public void Reconnect(string alias) => Connect(alias);

        /// <summary>Keeps the account but narrows its grant so it no longer binds memories, as revoking Photos read does.</summary>
        public void RevokePhotos(string alias) =>
            Bind(alias, store.ReadAccountsAsync(default).Result.Single(account => account.Alias == alias).Revision, new FeatureCollection());

        /// <summary>Sets the owner's display time zone.</summary>
        public void UseTimeZone(TimeZoneInfo zone)
        {
            var preferences = Substitute.For<IUserDisplayPreferences>();
            preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(new DisplayPreferences("sage", zone));
            user.Features.Set(preferences);
        }

        /// <summary>Runs a memories sync as the owner's job on <paramref name="alias"/>.</summary>
        public async Task<JobOutcome> SyncAsync(string alias)
        {
            var registration = user.Services.GetServices<JobRegistration>().Single(job => job.Kind == PhotosJobKinds.SyncMemories);
            var payload = JsonSerializer.Serialize(new DashboardJobPayload("Photos", "Sync memories", null));
            var id = Guid.NewGuid();
            var attempt = new Attempt(new(id, Guid.NewGuid(), PhotosJobKinds.SyncMemories, 1, alias, new(user.Id, id, Guid.NewGuid())), user,
                registration.Connection);
            return await registration.RunAsync(user.Services.GetRequiredService<IJobHandlerResolver>(), payload, attempt, default);
        }

        /// <summary>The owner's on-demand photo library, as the Photos pane reads it.</summary>
        public IUserPhotoLibrary Library => user.Features.Get<IUserPhotoLibrary>()!;

        /// <summary>Builds the owner's "On this day" card the way Today does.</summary>
        public Task<Card?> CardAsync() =>
            user.Services.GetServices<ITodayCardContributor>().Single(card => card.Id == "photos-on-this-day")
                .GetCardAsync(user, default);

        private void Bind(string alias, Guid revision, FeatureCollection features)
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Alias.Returns(alias);
            account.Provider.Returns(host._kind);
            account.DisplayName.Returns(alias);
            account.Features.Returns(features);
            grants.Set(alias, revision, account);
            user.Features.SetKeyed<IConnectedAccount>(alias, account);
        }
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

/// <summary>
/// A scripted photo server: memories come from <see cref="Memories"/>, albums from <see cref="Albums"/>, pages from
/// <see cref="Photos"/> (keyed by album ID, or "recent") in slices of the requested size, and links use <see cref="LinkBase"/>.
/// </summary>
internal sealed class FakePhotoServer : IPhotoMemoriesFeature, IPhotoLibraryFeature
{
    public List<PhotoAlbum> Albums { get; } = [];
    public Dictionary<string, List<PhotoItem>> Photos { get; } = [];
    public List<(string Collection, string? Cursor, int Size)> PageReads { get; } = [];
    public int AlbumReads { get; private set; }
    public Exception? LibraryFailure { get; set; }

    public Task<IReadOnlyList<PhotoAlbum>> ListAlbumsAsync(CancellationToken ct)
    {
        AlbumReads++;
        return LibraryFailure is { } failure
            ? Task.FromException<IReadOnlyList<PhotoAlbum>>(failure)
            : Task.FromResult<IReadOnlyList<PhotoAlbum>>([.. Albums]);
    }

    public Task<PhotoPage> ReadPageAsync(PhotoCollection collection, string? cursor, int size, CancellationToken ct)
    {
        var key = collection.AlbumId ?? "recent";
        PageReads.Add((key, cursor, size));
        if (LibraryFailure is { } failure)
            return Task.FromException<PhotoPage>(failure);
        var items = Photos.GetValueOrDefault(key) ?? [];
        var start = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        var page = items.Skip(start).Take(size).ToArray();
        return Task.FromResult(new PhotoPage(page, start + size < items.Count ? (start + size).ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    public Uri? AlbumLink(string albumId) => LinkBase is { } server ? new Uri(server, $"albums/{albumId}") : null;

    public List<PhotoMemory> Memories { get; } = [];
    public Exception? Failure { get; set; }
    public List<DateOnly> Reads { get; } = [];

    /// <summary>The server's link base, or null for a server without https links.</summary>
    public Uri? LinkBase { get; set; } = new("https://photos.example.test/");

    public Task<IReadOnlyList<PhotoMemory>> ReadOnThisDayAsync(DateOnly date, CancellationToken ct)
    {
        Reads.Add(date);
        return Failure is { } failure
            ? Task.FromException<IReadOnlyList<PhotoMemory>>(failure)
            : Task.FromResult<IReadOnlyList<PhotoMemory>>([.. Memories]);
    }

    public Uri? WebLink(string photoKey) => LinkBase is { } server ? new Uri(server, $"photos/{photoKey}") : null;
}
