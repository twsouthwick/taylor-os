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
    private readonly ConcurrentDictionary<Guid, DisplayPreferences> _display = new();
    private readonly ConcurrentDictionary<(Guid, ChangeTopic), CancellationTokenSource> _changes = new();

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
    public void Poll(Guid owner) => Poll(owner, IUserDesign.Changed);

    private void Poll(Guid owner, ChangeTopic topic)
    {
        if (_changes.TryRemove((owner, topic), out var changes))
        {
            changes.Cancel();
        }
    }

    public IChangeToken Watch(Guid owner) => Watch(owner, IUserDesign.Changed);

    private IChangeToken Watch(Guid owner, ChangeTopic topic) =>
        new CancellationChangeToken(_changes.GetOrAdd((owner, topic), _ => new CancellationTokenSource()).Token);

    public IUserDesign For(Guid owner) => new Owner(this, owner);
    public IUserDisplayPreferences DisplayFor(Guid owner) => new DisplayOwner(this, owner);

    public IUserChanges Changes(Guid owner) => new OwnerChanges(this, owner);

    private sealed class DisplayOwner(FakeDesignStyles store, Guid owner) : IUserDisplayPreferences
    {
        private static readonly DisplayPreferences Default = new(DashboardTheme.DefaultId, null);

        public Task<DisplayPreferences> GetAsync(CancellationToken ct) => Task.FromResult(store._display.GetValueOrDefault(owner, Default));

        public Task SetThemeAsync(string themeId, CancellationToken ct) =>
            Save(prefs => prefs with { Theme = themeId });

        public Task SetTimeZoneAsync(string? zoneId, CancellationToken ct) =>
            Save(prefs => prefs with { TimeZone = zoneId is null ? null : TimeZoneInfo.FindSystemTimeZoneById(zoneId) });

        private Task Save(Func<DisplayPreferences, DisplayPreferences> update)
        {
            store._display.AddOrUpdate(owner, _ => update(Default), (_, current) => update(current));
            store.Poll(owner, IUserDisplayPreferences.Changed);
            return Task.CompletedTask;
        }
    }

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
        public IChangeToken Watch(ChangeTopic topic) => topic == IUserDesign.Changed || topic == IUserDisplayPreferences.Changed
            ? store.Watch(owner, topic) : NullChangeToken.Singleton;
    }
}
