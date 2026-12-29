using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Mountains;

/// <summary>
/// Builds each saved resort through the <see cref="ISkiResortFeatureContext"/> chain and keys it on the user by its ID.
/// Resorts load on first read, so scopes that never read them don't query the store. After the owner's resorts change, the
/// next read rebuilds only the resorts whose saved row changed, adds new ones and removes deleted ones; the other hosts and
/// their features stay as they are. Each host's features come from the scope's <see cref="FeatureHostLifetime"/>, so its
/// registered resources are released when it is replaced or removed, or when the user is disposed. A host's change token
/// fires only when a read replaces or removes it: owner-change watches also expire on a poll without a write, so they're
/// kept internal to deciding whether to reread, and the user's change token signals that a reread is due. Providers bind
/// resort features by the owner's provider choices, so when the set of enabled providers changes every resort is rebuilt.
/// </summary>
internal sealed class UserSkiResorts(ITayOsUser user, IServiceProvider services) : IUserSkiResorts
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, Built> _built = [];
    private IChangeToken? _changed;
    private string? _providers;

    public async Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return user.Features.GetAll<ISkiResort>();
    }

    public async Task<ISkiResort?> GetAsync(long id, CancellationToken ct)
    {
        await LoadAsync(ct);
        return user.Features.GetKeyed<ISkiResort>(Key(id));
    }

    private async Task<string> ReadEnabledProvidersAsync(CancellationToken ct) =>
        user.Features.Get<IUserProviders>() is { } choices
            ? string.Join(';', (await choices.ListAsync(ct)).Where(choice => choice.Enabled)
                .Select(choice => choice.Provider.Id).Order(StringComparer.Ordinal))
            : "";

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private async Task LoadAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _changed) is { HasChanged: false })
            return;

        await _gate.WaitAsync(ct);
        try
        {
            if (_changed is { HasChanged: false })
                return;

            // Watch before reading, so a change that commits while the resorts load still reloads them on the next read.
            var changed = new CompositeChangeToken([user.Changes.Watch(ISkiResorts.Changed), user.Changes.Watch(IUserProviders.Changed)]);
            var saved = await user.SavedSkiResorts.ListAsync(ct);
            var providers = await ReadEnabledProvidersAsync(ct);
            var rebindAll = _providers is not null && providers != _providers;
            var chain = services.GetService<IFeatureChain<ISkiResortFeatureContext>>();
            var lifetime = services.GetRequiredService<FeatureHostLifetime>();
            var rebuilt = new List<Built>();
            try
            {
                foreach (var resort in saved.Where(resort => rebindAll || !_built.TryGetValue(resort.Id, out var built) || built.Saved != resort))
                {
                    var replaced = new CancellationTokenSource();
                    var host = new SkiResort(resort.Id, resort.Name, resort.Latitude, resort.Longitude, resort.Elevation, resort.Link,
                        lifetime.CreateFeatures(), new CancellationChangeToken(replaced.Token));
                    rebuilt.Add(new(resort, host, replaced));
                    if (chain is not null)
                        await chain.AddFeaturesAsync(new Context(host, services, user), ct);
                }
            }
            catch
            {
                foreach (var built in rebuilt)
                    await FeatureHostLifetime.ReleaseAsync(built.Host);
                throw;
            }

            var ids = saved.Select(resort => resort.Id).ToHashSet();
            foreach (var removed in _built.Values.Where(built => !ids.Contains(built.Saved.Id)).ToArray())
            {
                _built.Remove(removed.Saved.Id);
                await user.Features.RemoveKeyedAsync<ISkiResort>(Key(removed.Saved.Id));
                removed.Replaced.Cancel();
            }
            // IDs grow as resorts are added, and a replaced resort keeps its place, so the keyed order stays the saved order.
            foreach (var built in rebuilt)
            {
                var previous = _built.GetValueOrDefault(built.Saved.Id);
                _built[built.Saved.Id] = built;
                await user.Features.SetKeyedAsync<ISkiResort>(Key(built.Saved.Id), built.Host);
                previous?.Replaced.Cancel();
            }
            _providers = providers;
            Volatile.Write(ref _changed, changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record Built(SavedSkiResort Saved, ISkiResort Host, CancellationTokenSource Replaced);

    private sealed record SkiResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link,
        IFeatureCollection Features, IChangeToken ChangeToken) : ISkiResort;

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;
}
