using System.Collections.Concurrent;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Components;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// An in-memory stand-in for the owner-scoped design style store, validating against the host's real catalog. Each owner's
/// saved style is private; a successful save publishes <see cref="IUserDesign.Changed"/> to that owner only.
/// </summary>
internal sealed class FakeDesignStyles
{
    private readonly ConcurrentDictionary<Guid, string> _saved = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _changes = new();

    public DesignStyleCatalog Catalog { get; } = DesignStyles.Load();

    /// <summary>When set, the next save throws it instead of saving.</summary>
    public Exception? FailNextSave { get; set; }

    /// <summary>When set, saves wait for it before committing.</summary>
    public Task? HoldSaves { get; set; }

    public string? Saved(Guid owner) => _saved.GetValueOrDefault(owner);

    /// <summary>Saves directly, as another session would, and notifies the owner.</summary>
    public void Save(Guid owner, string styleId)
    {
        _saved[owner] = styleId;
        Poll(owner);
    }

    /// <summary>Fires the owner's change token without a change, as the platform's poll deadline does.</summary>
    public void Poll(Guid owner)
    {
        if (_changes.TryRemove(owner, out var changes))
        {
            changes.Cancel();
        }
    }

    public IChangeToken Watch(Guid owner) =>
        new CancellationChangeToken(_changes.GetOrAdd(owner, _ => new CancellationTokenSource()).Token);

    public IUserDesign For(Guid owner) => new Owner(this, owner);

    /// <summary>Watches <paramref name="owner"/>'s design changes and nothing else.</summary>
    public IUserChanges Changes(Guid owner) => new OwnerChanges(this, owner);

    private sealed class Owner(FakeDesignStyles store, Guid owner) : IUserDesign
    {
        public IReadOnlyList<DesignStyle> Styles => store.Catalog.Styles;

        public Task<DesignStyle> GetAsync(CancellationToken ct) => Task.FromResult(store.Catalog.Resolve(store.Saved(owner)));

        public async Task SetAsync(string styleId, CancellationToken ct)
        {
            if (store.HoldSaves is { } hold)
            {
                await hold;
            }
            if (store.FailNextSave is { } failure)
            {
                store.FailNextSave = null;
                throw failure;
            }
            if (store.Catalog.Find(styleId) is null)
            {
                throw new UnknownDesignStyleException(styleId);
            }
            store.Save(owner, styleId);
        }
    }

    private sealed class OwnerChanges(FakeDesignStyles store, Guid owner) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => topic == IUserDesign.Changed ? store.Watch(owner) : NullChangeToken.Singleton;
    }
}
