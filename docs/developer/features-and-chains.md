# Features and chains

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Feature hosts and feature chains

### Provider feature API quick reference

- **Implement a link.** In [`TayOs.Core`](../../src/TayOs.Core/Services/FeatureContext.cs),
  `IFeatureProvider<in TContext>` defines `ValueTask AddFeaturesAsync(TContext context, Func<ValueTask> next, CancellationToken ct)`.
  `IFeatureContext<out THost>` exposes `Host`, the owning scope's `Services`, and
  `RegisterForDispose(IAsyncDisposable resource)`.
- **Register it.** In [`TayOs.Plugins`](../../src/TayOs.Plugins/FeatureChain.cs), call
  `tayOs.AddFeatureProvider<TContext, TProvider>(order: 0)` on the
  [`ITayOsBuilder`](../../src/TayOs.Plugins/TayOsBuilder.cs) from your `Add<Provider>()` extension.
  Make the link internal; registration makes it a singleton. Stand aside if the host doesn't apply
  and call `next()` once on both the applicable and inapplicable paths. See [ordering and lifetime](#ordering-and-lifetime).
- **Publish and read by type.** The [`IFeatureHost`](../../src/TayOs.Core/Services/ConnectedAccounts.cs) exposes
  `Features`. Publish ordinary features with `context.Host.Features.Set<T>(feature)` and read them with
  `host.Features.Get<T>()` (`null` if absent). Use the grant-aware account binding below for
  provider account capabilities. **Feature presence is not authorization:** check the grant,
  revision and required approval when committing a write.
- **Check availability at dispatch.** Call [`user.Providers.RequireEnabledAsync(registration, ct)`](../../src/TayOs.Core/Services/IntegrationProviders.cs)
  immediately before dispatching to a provider, even from a previously bound feature. Registered providers
  are available by default and act only on what the owner configured; a `RequiresSetup` provider stays
  off until the owner sets it up. Availability isn't permission to use a saved source: also recheck that
  the item is still present, active and eligible immediately before using it. Keep interactive search and
  preview separate from saves and recurring work. See [Open-Meteo's forecast feature](../../src/Providers/TayOs.Provider.OpenMeteo/OpenMeteoProvider.cs)
  and [registering integrations](development.md#registering-integrations).

| Core context → host | Binding and lookup | Working example |
| --- | --- | --- |
| [`IUserFeatureContext`](../../src/TayOs.Core/Services/ITayOsUser.cs) → `ITayOsUser` | Publish owner-bound features on `Host.Features`; use `Watch(ChangeTopic)` to include an owner topic in the user's change token. | [News user link](../../src/TayOs.News/UserFeedsLink.cs) and [registration](../../src/TayOs.News/FeedSourceBinder.cs) |
| [`IAccountFeatureContext`](../../src/TayOs.Core/Accounts/AccountProviders.cs) → [`IConnectedAccount`](../../src/TayOs.Core/Services/ConnectedAccounts.cs) | Match your exact row with `ProviderRow<TRow>()`, then use `Bind<T>(create)` to publish only when allowed and the factory returns a feature. Map each capability with [`AddAccountScopes` or `AddCredentialAccountAccess`](../../src/TayOs.Plugins/TayOsBuilder.cs). A decorator can use `Deny<T>()` to remove a bound feature and record the denial for `account.IsNotAllowed<T>()`. | [Google binding](../../src/Providers/TayOs.Provider.Google/GoogleAccountProvider.cs) and [OAuth scopes](../../src/Providers/TayOs.Provider.Google/GoogleExtensions.cs); [CalDAV binding](../../src/Providers/TayOs.Provider.CalDav/CalDavAccountProvider.cs) and [credential access](../../src/Providers/TayOs.Provider.CalDav/CalDavExtensions.cs) |
| [`IFeedFeatureContext`](../../src/TayOs.Core/Feeds/FeedSources.cs) → `IFeedSource` | Publish features only for supported kinds and when any required credential is present. Fetch through the host-provided `FetchAsync(FeedValidators? validators, CancellationToken ct)` to preserve its SSRF and credential checks. When `IsPreview` is true, do not read or write stored provider state. | [RSS/OPML binding](../../src/Providers/TayOs.Provider.Rss/RssFeedProvider.cs) and [registration](../../src/Providers/TayOs.Provider.Rss/RssExtensions.cs) |
| [`ISkiResortFeatureContext`](../../src/TayOs.Core/Mountains/SkiResorts.cs) → `ISkiResort` | Use `Host.Latitude`, `Host.Longitude` and `Host.Elevation` to publish features only where supported. | [Snow forecast links](#ski-resort-links), the [SNOTEL snow depth link](../../src/Providers/TayOs.Provider.Nrcs/SnotelLink.cs); [Traffic's nearby cameras link](../../src/TayOs.Traffic/NearbyTrafficCamerasLink.cs) and [tests](../../tests/TayOs.Traffic.Tests/NearbyTrafficCamerasTests.cs) |
| [`IWeatherPlaceFeatureContext`](../../src/TayOs.Core/Weather/WeatherProviders.cs) → `IWeatherPlace` | Use `Host.Latitude` and `Host.Longitude` to publish features only where supported. Look up capabilities on the place's `Features`. | [NOAA radar and alert links](../../src/Providers/TayOs.Provider.Noaa/NoaaPlaceLinks.cs) and [registration](../../src/Providers/TayOs.Provider.Noaa/NoaaExtensions.cs) |

**Host infrastructure, not provider authoring:** Host creators use
[`IFeatureChain<TContext>.AddFeaturesAsync(context, ct)`](../../src/TayOs.Plugins/FeatureChain.cs) before
handing out the host. `AddFeaturePolicy<TContext, TProvider>()` in the same file is for host-owned
invariants such as the [account grant filter](../../src/TayOs.Data/ConnectedAccountResolver.cs).

### Ordering and lifetime

The host exposes its `Features` and `ChangeToken`, not its setup context. Account grants and token
sources and feed credentials stay in their contexts; features capture only what they need.

If a saved account grant can't be read, the owner still has a configured account keyed by
its alias. It carries `AccountGrantUnreadable` instead of granted capabilities; no provider
links run. Connections offers the provider's normal sign-in flow to replace the grant in
place, or removal. Work bound to an unreadable account requires reconnecting before retry.

Each host gets one fixed context:

| Context | Host | Additional read-only setup |
| --- | --- | --- |
| `IUserFeatureContext` | `ITayOsUser` | `Watch(ChangeTopic)` |
| `IAccountFeatureContext` | `IConnectedAccount` | `Access`, `Revision`, `Tokens`, `Http`, `IsCurrentClient`, `Allows(Type)`, `ProviderRow<TRow>()` |
| `IFeedFeatureContext` | `IFeedSource` | `User`, `OwnerId`, `IsPreview`, `CredentialRevision`, `CredentialRequired`, `Credential`, `FetchAsync` |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | `User`, `OwnerId` |
| `ISkiResortFeatureContext` | `ISkiResort` | `User`, `OwnerId` |

Register an internal link from its owning module or provider's `Add<Area>()` or
`Add<Provider>()` extension: `tayOs.AddFeatureProvider<TContext, TProvider>(order: 0)`.
Provider links decide whether the host applies to them; shared code does not branch on
provider, module or feature IDs. Links are singletons: don't keep per-host state on the link or
inject scoped dependencies into it. Resolve scoped dependencies from `context.Services`.
Compatible base-context links also run, including links for `IFeatureContext<IFeatureHost>`.
The singleton chain resolves each link through `IFeatureProviderResolver` from the current context's
scope only when execution reaches that link.
Links run in ascending order, preserving registration order for ties. The first registration
of a context/provider pair wins. At order `0` the owner binds before calling `next()`. A positive-order
decorator reads the earlier feature with `Features.Get<T>()`, wraps, replaces or removes it, then
calls `next()`. A negative-order wrapper can act before and after `await next()` to wrap the
remaining links. Call `next()` once even when the link doesn't apply, and don't store it.
Host-owned invariant policies use `AddFeaturePolicy<TContext, TProvider>()` to wrap even the
outermost ordinary links. Feature hosts keep writable collections; read-only provider metadata
is not a feature host.

Create a host's feature collection with the scope's
[`FeatureHostLifetime.CreateFeatures()`](../../src/TayOs.Core/Services/FeatureHostLifetime.cs).
Links transfer ownership of resources created for that host with `context.RegisterForDispose(resource)`;
don't register DI-owned services or share the host's feature collection with a different host.
Resources are released in reverse registration order on failed binding, keyed replacement or removal,
or at scope disposal for hosts still alive. Disposal errors are logged without skipping other resources.

`AddKeyed<T>(key, item)` adds an entry by feature type and ordinal string key and rejects
duplicates. Use `TryAddKeyed<T>` to leave an existing entry alone, `RemoveKeyed<T>` to remove
one, `GetKeyed<T>` to look one up (null if missing), and `GetAll<T>()` for an insertion-order
snapshot. `SetKeyed<T>` replaces an entry without moving it. Different types may use the same key.
Removing and re-adding puts the entry last. Prefer `SetKeyedAsync<T>` and `RemoveKeyedAsync<T>`
in asynchronous host code so resource disposal can be awaited without blocking. Expose typed accessors and refresh the owning entries,
not the entire user, when their change tokens invalidate a read.

### User scopes

`TayOsUsers.OpenAsync` runs the user chain (`TayOsUserHost` in `TayOs.Data`) for requests,
interactive circuits and job handlers. The owner-bound `IUserData` and `IUserChanges` features are
set before the first link runs. DI supplies owner-independent dependencies only; user links
construct user-bound features from `context.Host`. User links can resolve optional dependencies only
when needed. In particular, the account link doesn't resolve the binder or its OAuth settings if
there are no readable grants, and weather places aren't loaded until a place read.

### Feed hosts and keyed entries

News binds followed `IFeedSource` hosts and adds them to the user by ID. Read them with
`user.Feeds` or `user.Feed(id)` (null if not followed). In long-lived scopes, use
`await user.ReadFeedsAsync(ct)` or `await user.ReadFeedAsync(id, ct)`: the `IUserFeedRefresh`
adapter reconciles feed entries after `ChangeTopic.FeedSources` fires.

An order-zero link such as `RssFeedProvider` binds only the kinds it reads (`IFeedEntriesFeature`
for feeds, `IFeedListFeature` for OPML lists) and stands aside if a required credential is missing.
Use `context.FetchAsync` to preserve SSRF, credential and login-page checks. The chain also
binds previews for URL validation and uploaded OPML (`IsPreview` is true, `Id` is empty);
previews aren't keyed entries and must not read or write stored provider state. News's read policy
awaits `next()`, then adds `PausedFeedSource` or `FeedSignInRequired` as appropriate and removes
read features, so a decorator or wrapper cannot make those sources readable.

### Weather place links

The Weather Overview lists all saved places and maps their latest recorded temperatures and alerts
without a separate refresh or a map service. Its [bundled world outline](../../src/TayOs.Panes/wwwroot/weather/world-outline.svg)
comes from [Natural Earth 1:110m Land, v5.1.2](https://github.com/nvkelso/natural-earth-vector/blob/v5.1.2/geojson/ne_110m_land.geojson)
([public domain](https://www.naturalearthdata.com/about/terms-of-use/)). The SVG uses the equirectangular
projection (`longitude + 180`, `90 - latitude`) with coordinates rounded to 0.1 degrees. Places whose pins would overlap
on a phone share one cluster pin, which expands into a list of those places below the map.

Each saved weather place is an `IWeatherPlace` host (`Id`, `Name`, `Latitude` and `Longitude`) built by
the `IWeatherPlaceFeatureContext` chain, whose `OwnerId` is the owner who saved it. The Weather module's
`IUserFeatureContext` owner link creates the user's store with `ActivatorUtilities`, opening contexts through
`user.Data`, and adds it as `user.SavedWeatherPlaces`, with `user.DailyWeather` and `IUserWeatherPlaces`, read as
`user.WeatherPlaces`. Places load on its first `ListAsync` or `GetAsync`, not when the user opens, so requests, jobs
and hosts that never read weather don't query the weather store. Each place is then added to the user's features with
`AddKeyed(id, place)`, in list order. The store publishes an owner change when a place is saved, renamed, removed or
made the default; the places' `ChangeToken`, watched through `user.Changes`, fires and the next read rebuilds them
all. Replacing a place releases the resources its links registered, and disposing the user releases the rest.

`TayOs.Provider.OpenMeteo` binds `IForecastFeature`, which carries its `WeatherCredit`, everywhere.
`TayOs.Provider.Noaa` binds `IRadarFeature` and
`IAlertFeature` only inside NOAA/NWS coverage. Coverage is the provider's own check on the coordinates
and makes no network call; a covered point the service rejects still reads as not covered. Readers
treat a missing radar or alert feature as not covered and a missing forecast as unavailable. A module
can override a provider with a positive-order link; the Weather module's `LatestWeatherLink` at order
100 records reads this way. Place search isn't tied to a place, so it
stays a module service, `IWeatherPlaceSearch`.

### Ski resort links

Each saved ski resort is an `ISkiResort` host (`Id`, `Name`, `Latitude`, `Longitude`, optional `Elevation` in metres
and optional conditions `Link`) built by the `ISkiResortFeatureContext` chain, whose `OwnerId` is the owner who saved
it. The `TayOs.Mountains` owner link adds the user's store as `user.SavedSkiResorts` and `IUserSkiResorts`, read as
`user.SkiResorts`. Like weather places, resorts load on the first `ListAsync` or `GetAsync`. Unlike weather places, a
change rebuilds only the resort that changed: the store publishes `ISkiResorts.Resort(id)` when a resort is added,
renamed or removed, and the owner link watches `ISkiResorts.Changed`, so the user's change token fires. The next read
compares the saved rows with the built hosts, replaces a changed resort with `SetKeyedAsync` and removes a deleted one
with `RemoveKeyedAsync`. A resort's `ChangeToken` fires only when that read replaces or removes it; owner-change watches
also expire on a poll without a write, so they stay internal to the reread check. Because providers bind by the
owner's provider choices, the owner link also watches `IUserProviders.Changed`, and a read after the set of enabled
providers changes rebuilds every resort.

`TayOs.Provider.Nrcs` binds `ISnowDepthFeature` to resorts with an active USDA NRCS SNOTEL station within 30 km,
preferring one within 600 m of the resort's elevation. It's off until the owner turns it on in Connections › Ski resorts
(`RequiresSetup`). Until then it makes no requests for them, and resorts inside a coarse offline box around SNOTEL's
area get an `ISnowDepthSetup` marker whose card region links to turn it on. Once it's on, the link chooses the station
from a station list that is shared across owners and requested at most daily, even after a failure; if the list has
never been read, the resort is built without the feature. The Ski pane renders a capability on a resort's card through an
`ISkiResortCardRegion` that the capability's owner registers; regions apply only to resorts with their feature.
Avalanche providers key `IAvalancheDangerFeature` by provider ID, so neither overwrites evidence
from another center at a shared boundary. The owner must enable a source in Settings before it fetches anything.
Public zone catalogs use bounded, shared 30-minute refreshes with last-good fallback. The Ski pane labels expired
ratings as stale and always links a displayed zone to the authoritative forecast.

The Traffic module binds `INearbyTrafficCameras` on resorts from the registered camera catalogs, reading nothing until the
card asks, and then only after the owner turns nearby cameras on.

`ISnowForecastFeature` provides rolling 24-hour and 72-hour snowfall, a five-day local outlook, and snow
level when the source provides it. Today's amount covers only the rest of the day. Accumulations that cross
a window boundary are prorated; gaps are unavailable, not zero. Each read checks the owner's provider choice
before looking up the forecast. Forecasts are cached for 15 minutes by NWS gridpoint or Open-Meteo coordinates
and elevation. NWS point-to-grid mappings are cached for 24 hours.
While a resort card is open, it refreshes its rolling windows every five minutes and retries failed
reads after one minute. Closing the pane cancels pending reads.

`IPassConditionsFeature` reports the three nearest passes and keeps each report's direction restrictions, update time,
agency link, and credit. Providers call `AddPassConditions` to combine their contributions rather than overwrite an
existing feature. WSDOT matches its RSS reports to its KML locations within 60 km of a resort. Its separate **Mountain
pass conditions** opt-in under Connections › Ski resorts defaults to off and doesn't change Traffic cameras. A shared refresh
runs at most once per ten minutes, and the Ski card marks the last good reports when a refresh fails.

The NWS provider prefers its forecast over Open-Meteo within a conservative offline footprint. The bundled
geometry comes from the public-domain [NWS Public Forecast Zones](https://www.weather.gov/gis/publiczones)
release **z_16ap26** (April 16, 2026). The [generator](../../scripts/generate-nws-snow-coverage.py) unions
state zones, simplifies at 0.005 degrees around a 0.02-degree inward buffer, and verifies that the
result stays inside the published coverage. Resorts near borders or coasts and in small excluded pockets
can consequently use Open-Meteo even where NWS could serve them; routing never calls either provider.

### Worked examples

**Provider link.** In [OpenMeteoProvider.cs](../../src/Providers/TayOs.Provider.OpenMeteo/OpenMeteoProvider.cs),
the internal `OpenMeteoForecastLink` implements `IFeatureProvider<IWeatherPlaceFeatureContext>`.
It uses the injected provider, the user's provider choices and the host's coordinates without
retaining the context:

```csharp
public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
{
    var place = context.Host;
    place.Features.Set<IForecastFeature>(new Forecast(provider, context.User.Providers, place.Latitude, place.Longitude));
    return next();
}
```

Register it from `AddOpenMeteo()` with
`builder.AddFeatureProvider<IWeatherPlaceFeatureContext, OpenMeteoForecastLink>()`.

**Override link.** A Weather module decorator implements the same context contract. Register
`builder.AddFeatureProvider<IWeatherPlaceFeatureContext, ForecastDecorator>(order: 10)` from
the owning `Add<Area>()`. In `AddFeaturesAsync`, wrap only an existing forecast:

```csharp
var features = context.Host.Features;
if (features.Get<IForecastFeature>() is { } forecast)
    features.Set<IForecastFeature>(new DecoratedForecast(forecast));
return next();
```

`DecoratedForecast` implements `IForecastFeature`, forwarding attribution and cancellation to the
wrapped feature. To deny an account feature instead, use `context.Deny<T>()` in an account link
to remove it and record the denial for `account.IsNotAllowed<T>()`.

**New host.** For a new per-entity capability, follow the saved-place implementation end to end:
declare `IWeatherPlace : IFeatureHost` and `IWeatherPlaceFeatureContext :
IFeatureContext<IWeatherPlace>` in Core. In the owning module, define the host and its context:

```csharp
private sealed record WeatherPlace(long Id, string Name, double Latitude, double Longitude,
    IFeatureCollection Features, IChangeToken ChangeToken) : IWeatherPlace;

private sealed record Context(IWeatherPlace Host, IServiceProvider Services, ITayOsUser User) : IWeatherPlaceFeatureContext;
```

In [UserWeatherPlaces.cs](../../src/TayOs.Weather/UserWeatherPlaces.cs), watch for owner changes before reading saved rows.
Construct each host with `FeatureHostLifetime.CreateFeatures()` and that change token. If a chain is registered, await
`chain.AddFeaturesAsync(new Context(host, services, user), ct)` with the owning scope's services and opened user before
publishing the host. Publish the completed places as keyed entries on `user.Features`.
To add another host, repeat that pattern with the new entity's own typed context, owner-scoped
store and change lifetime.

Test a link with a fake context, a fresh `FeatureCollection` and a real test DI scope. Seed
the earlier feature when testing an override. For behavior that depends on multiple links,
register them on a test `ITayOsBuilder`, run the chain, and assert the resulting features.
Cover missing or inapplicable features and use fake grants, tokens and HTTP dependencies;
do not use a real mailbox.

See the [feature-chains skill](../../.agents/skills/feature-chains/SKILL.md) for file and test checklists.
