---
name: feature-chains
description: Add or change feature-host contexts, provider and decorator links, or keyed features for Taylor OS users, connected accounts, feeds, saved weather places, and saved ski resorts.
---

# Feature chains

Start with the [provider feature API quick reference](../../../docs/developer/features-and-chains.md#provider-feature-api-quick-reference)
for Core contracts, Plugins registration, the host-only APIs, and source examples. See
[ordering and lifetime](../../../docs/developer/features-and-chains.md#ordering-and-lifetime) for chain behavior.

## Pick the context

Add a link, not a host, when the capability belongs to an existing host:

| Context | Host | When bound |
| --- | --- | --- |
| `IUserFeatureContext` | `ITayOsUser` | When an owner is bound to a user scope |
| `IAccountFeatureContext` | `IConnectedAccount` | When the user link or a revision-fenced job binds a readable grant |
| `IFeedFeatureContext` | `IFeedSource` | When News binds followed sources or a preview |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | On the first `user.WeatherPlaces` list or lookup |
| `ISkiResortFeatureContext` | `ISkiResort` | On the first `user.SkiResorts` list or lookup |

Calendar capabilities stay on accounts;
weather place search stays a module service. Account rows already belong to providers: map an
internal `ProviderAccountRow` in the provider's schema through `IDbModelBuilderPlugin`, using
`ProviderAccountRow.Configure` for the common columns and connection foreign key. Register it with
`AddAccountProvider<TProvider, TRow>()`; `ProviderAccountStore<TRow>` handles protections and fences.
The platform creates each user's store from a user link; read it with `user.AccountStore(provider)`, not from DI.
Add columns only for durable provider-specific state. `LoadAllAsync` reads one provider's grants in
one query; binding a loaded grant does not reread it. `ProviderRow<TRow>()` gives only the matching
provider's links their row; the context exposes no grant.

## Read accounts on a user

Use `user.Accounts` to enumerate and `user.Account(alias)` to look up a bound account. The platform
loads the owner's saved grants once per provider when the scope opens. An unreadable grant binds an
`AccountGrantUnreadable` marker instead of running the capability chain. A later user link can use
`AddKeyed<IConnectedAccount>` to contribute an account or `SetKeyedAsync<IConnectedAccount>` to replace one
without moving it. In a long-lived scope use `ReadAccountsAsync(ct)` or `ReadAccountAsync(alias, ct)`
to replace only invalidated bound accounts and reconcile newly added or removed aliases before reading.
`user.IsAccountProviderUnavailable(alias)` distinguishes a readable grant with no binding provider
from a missing grant or a bound account with `AccountGrantUnreadable`. `account.Access` is for display. Revision-fenced work uses
`user.BindAccountAsync(alias, revision, ct)` to bind from the matching stored grant,
not from a user entry. A changed revision is reported separately from a missing grant, unavailable
provider or unreadable grant that requires reconnecting. Use `user.ReadAccountRevisionAsync<TFeature>(alias, ct)` for admission checks that require
a currently granted feature.

## Add an account provider

1. Implement `IAccountProvider` (its kind) and an internal `IFeatureProvider<IAccountFeatureContext>`
   link in `src/Providers/TayOs.Provider.<Vendor>/<Vendor>AccountProvider.cs` (see `GoogleAccountProvider.cs`).
   Register both from `Add<Provider>()`:
   `AddAccountProvider<TProvider, TRow>(...)`, `AddAccountScopes(...)` for each access area and the
   features it covers, and `AddFeatureProvider<IAccountFeatureContext, TLink>()` at order `0`.
2. In the link, call `next()` without changes unless `context.ProviderRow<TRow>()` is the provider's own row. This
   lets fake and real providers sit side by side. Never branch on `context.Host.Provider.Id`.
3. Set each feature with `context.Bind<TFeature>(create)`, which sets it only when `Allows` permits it.
   Features capture `context.Tokens`, `context.Http`, `context.IsCurrentClient` and services from
   `context.Services`; read provider fields such as the provider account ID from the row.
4. Every feature the provider binds needs a scope request: the grant scope policy wraps the
   ordinary links and removes any covered feature the grant doesn't allow when `next()` returns.
   Map stable IDs registered by the area owner with `AddAccountAccessArea`; don't grant unregistered IDs.
5. Test by running the chain over a fake `IAccountFeatureContext` whose `ProviderRow<TRow>()` returns a
   row of the provider's type, as `GoogleTestServices` and `MicrosoftTestServices` do in their
   provider test projects. Cover the wrong row type and disallowed grant.

### Use server credentials instead of OAuth

- Implement `ICredentialAccountProvider`, derive the provider's internal row from
  `CredentialAccountRow`, and use `ProviderAccountRow.Configure` in the provider's schema.
  Register with `AddCredentialAccountProvider<TProvider, TRow>(kind, fields)` and
  `AddCredentialAccountAccess(...)` for every feature's access area instead of OAuth scopes.
- Declare Settings form fields by name, label and kind, with optional `Help` guidance. Validate submitted values, then verify
  the selected access with a successful read through the host-supplied client. Return only a
  stable, non-secret account identity and a safe default display name. Never include the
  address, payload or secret in diagnostics.
- Use `ICredentialAccountExchange` to turn submitted secrets into a storable credential and
  `ICredentialAccountTokenSource` to turn a saved key into short-lived authorization. Report saved
  key expiry on `ServerAccountCredential.ExpiresAtUtc`; override `CheckAsync` for safe refusals or
  warnings that require confirmation, and `RefuseInput` to refuse an unusable key type with a fixed
  reason before anything is sent (see `GitHubPatAccountProvider.cs`).
- Match `context.ProviderRow<TRow>()` before binding. Capture `context.Http`, which is already
  authenticated and origin-bound; do not read `context.Tokens`. The host handles destination
  checks, owner-confirmed private IP pins, bounded reads, and revision-fenced credential rejection.
  Never put an address with a secret path or query, or any other credential, on a feature contract or in outputs.

## Override an account feature

Put the decorator or denial link in `src/TayOs.<Area>/` and register it from that module's
`Add<Area>()` file at a positive order with `AddFeatureProvider<IAccountFeatureContext, TLink>(order)`.
Read the provider's feature with `context.Host.Features.Get<T>()` and wrap or replace it, or call
`context.Deny<TFeature>()` to remove it and record the denial for `account.IsNotAllowed<T>()`.
`ProviderRow<TRow>()` matches only the row's exact type, so a module link can't read provider rows. Don't
check provider IDs; check the feature or the module's own state. The grant scope filter still removes a
covered feature the grant doesn't allow, and markers and uncovered features stay. Test with
`AddFeatureProvider` on the resolver's test builder in `tests/os-web.Tests/Unit/ConnectedAccountResolverTests.cs`.
Cover the absent prior feature and confirm neither replacement nor denial bypasses the scope policy.

## Feed links

- Put the link in the provider and register `AddFeatureProvider<IFeedFeatureContext, TLink>()` at
  order 0 from its `Add<Provider>()` extension (see `src/Providers/TayOs.Provider.Rss/RssFeedProvider.cs`). Bind only
  the `Host.Kind` values it reads, and stands aside when `CredentialRequired` and `Credential` is null.
  Features capture the setup they need (owner, ID, kind, revision, credential, `FetchAsync`), never the
  context. When `IsPreview` is true, read and write no stored provider state.
- Decorators use a positive order. News's read policy wraps the ordinary links and marks paused
  and sign-in-required sources after `next()`, removing their read features.
- Read followed sources with `user.Feeds` and `user.Feed(id)`; News's user link adds them with
  `AddKeyed` (through `features.AddFeed(source)`). Don't add a resolver service. After work that
  follows or unfollows sources in a long-lived scope, read with `user.ReadFeedsAsync(ct)` or
  `user.ReadFeedAsync(id, ct)`, which rebind only the feed entries through `IUserFeedRefresh` once the
  feed-source token fires. Never rebuild the whole user.
- Test a feed link with a fake `IFeedFeatureContext` run through `IFeatureChain<IFeedFeatureContext>`,
  or with `FeedSourceBinder` from a test scope (see `tests/TayOs.News.Tests/Unit/FeedSourceLinksTests.cs`).
  Cover a missing credential, preview isolation and the read policy's markers; keep `FetchAsync`'s
  SSRF and credential checks.

## Weather place links

Put the link in the provider (see `src/Providers/TayOs.Provider.Noaa/NoaaPlaceLinks.cs`) and register it at
order 0 from `Add<Provider>()`. Bind a place feature (`IForecastFeature`, `IRadarFeature`, `IAlertFeature`) from the provider's
`IFeatureProvider<IWeatherPlaceFeatureContext>`, capturing the host's coordinates and any required
dependencies (such as `context.User.Providers`), not the context itself.
Bind only where the provider can serve the place, using its own coverage check without a network
call; readers treat a missing radar or alert feature as not covered. Keep attribution on the feature,
as `IForecastFeature.Credit`. Place search stays `IWeatherPlaceSearch`. Read places through
`user.WeatherPlaces` (`ListAsync`, `GetAsync(id)`); they load lazily, are keyed by ID on
`user.Features`, and rebuild after the store publishes a place change. Test a link with
`WeatherTestServices.PlaceAsync` and `WeatherPlaceTests.cs` in `tests/TayOs.Weather.Tests`.
Cover readings outside provider coverage and a positive-order override. The Weather module's
`LatestWeatherLink` (order 100, `src/TayOs.Weather/WeatherReadings.cs`) wraps the place's features to
record the latest reads. Register a replacement before order 100 if its results should be recorded.

## Ski resort links

Saved ski resorts are `ISkiResort` hosts (`Id`, `Name`, `Latitude`, `Longitude`, `Elevation`, `Link`) from
`TayOs.Mountains`. Bind a resort capability from a provider's `IFeatureProvider<ISkiResortFeatureContext>` at order 0,
using the resort's coordinates and the provider's own coverage check. Read resorts through `user.SkiResorts`
(`ListAsync`, `GetAsync(id)`); they load lazily, are keyed by ID on `user.Features`, and only a changed resort is
rebuilt. To show a capability on the Ski pane's resort cards, register an `ISkiResortCardRegion` (for example
`SkiResortCardRegion<TFeature, TRenderer>`) from the owner's pane inputs. Test links with
`tests/TayOs.Mountains.Tests/SkiResortHostTests.cs`; `TayOs.Provider.Nrcs`'s `SnotelLink` (tested in
`SnotelSnowDepthTests.cs`) is a provider example that binds from a shared, cached station list, and an opt-in
provider that binds a setup marker (`ISnowDepthSetup`) until the owner turns it on. Resorts rebuild when the owner's
enabled providers change.
A decorator after order 100 receives the recording wrappers; the store records the inner result,
not any changes the outer decorator makes to it.

## Presence markers on the user

When a pane or reader only needs to know whether the owner has a module's data (jobs, agent work,
Copilot sessions), derive `UserPresenceLink<TMarker>` in the module and register it with
`tayOs.AddUserPresence<TMarker, TLink>()`. Put the sealed marker type in Core. Name the owner
topics that change the answer and query only the owner's rows through `context.Host.Data`.
Readers call `user.ReadPresenceAsync<TMarker>(ct)` before `Features.Get<TMarker>()`. Test with
`tests/os-web.Tests/Unit/UserPresenceLinkTests.cs` and an owner-isolation check against PostgreSQL.

## Add a link

1. Implement `IFeatureProvider<TContext>` in the owning assembly. The link decides whether
   the host applies (for example by matching its exact provider row type); shared code does not
   branch on provider, module or feature IDs.
2. Register the link from the owner's `Add` extension. At order `0` owners bind before calling
   `next()`. Positive-order decorators wrap, replace or remove earlier features before calling
   `next()`. Negative-order links can run before and after `await next()`. Call `next()` once
   even when the link doesn't apply. Ties use registration order and duplicate context/provider
   registrations keep the first order. Host-owned policies such as the grant filter and News read
   markers use `AddFeaturePolicy` to wrap every ordinary link.
3. Change only `context.Host.Features`. Links are singletons; resolve scoped dependencies via
   `context.Services` and pass cancellation through. Transfer resources created for this host
   with `context.RegisterForDispose(resource)`, not DI-owned resources.
   Do not swap context inputs or put account grants, token sources or feed credentials on hosts.
   Keep commit-time grants, revision fences and approvals even when the feature is present.
4. Add tests in `tests/TayOs.<Area>.Tests/` or the provider test project, with a fake context,
   a feature collection, a test scope and fake inputs.
   Cover applicability and an absent prerequisite feature. Test a decorator over an earlier
   feature; use a real chain registration for ordering or scope behavior.

## Add a host

1. Add a host only for a distinct entity with its own capabilities and change lifetime. Keep the
   host and one `I<Host>FeatureContext` interface in `src/TayOs.Core/<Area>/` (see
   `Weather/WeatherProviders.cs`). The host exposes writable `Features` and a
   `ChangeToken`; the context exposes fixed setup inputs and the owning scope's `Services`.
2. Put the creator in the owning module, as in `src/TayOs.Weather/UserWeatherPlaces.cs`.
   Create the host's collection with the scope's `FeatureHostLifetime.CreateFeatures()`.
   Construct the context and await `IFeatureChain<TContext>` in the owning
   scope before publishing the host. Do not do async binding in a DI factory. The user chain runs
   in `TayOsUsers.OpenAsync`, after owner-bound `user.Data` and `user.Changes` are seeded.
   Pass the opened user explicitly; never resolve it or its data or changes from DI.
   Preserve owner isolation and rebuild invalidated entries in long-lived scopes. Keyed replacement and removal release
   the old host's resources; use the async keyed APIs. Remaining resources are released in
   reverse registration order per host at scope disposal.
3. Add owner-scope, cancellation and change-token tests in `tests/TayOs.<Area>.Tests/` with
   fake links (see `WeatherPlaceTests.cs`). For shared ordering and scope mechanics, use
   `tests/os-web.Tests/Unit/FeatureChainTests.cs`. Preserve negative tests for grant checks,
   approvals and feed SSRF policy. Update the [feature-chain guide](../../../docs/developer/features-and-chains.md)
   and this skill.

## Add keyed entries on the user

1. Give readers typed accessors in the Core contract file (see `src/TayOs.Core/Feeds/FeedSources.cs`).
   Use `GetKeyed<T>` and `GetAll<T>`. Keys are ordinal per type.
2. Add an `IUserFeatureContext` link in the owner assembly and register it from `Add<Area>()`
   (see `src/TayOs.News/UserFeedsLink.cs` and its registration in News). Use `AddKeyed<T>` for new
   entries, `TryAddKeyed<T>` to keep an existing entry, `SetKeyedAsync<T>` to replace it in place,
   and `RemoveKeyedAsync<T>` for a removed entry.
3. Put change-token reconciliation in the owner's entries adapter. See `UserAccountEntries` in
   `src/os-web/Services/TayOsUserFeatures.cs` for account refresh without eagerly resolving the
   OAuth binder, `UserFeedsLink.cs` for feed refresh, `UserWeatherPlaces.cs` for lazy place reads, and
   `src/TayOs.Mountains/UserSkiResorts.cs` for lazy reads that rebuild only the changed entry.
4. Add tests alongside the owning link's tests to cover discovery by key, adding and removing
   entries after invalidation, and leaving unrelated user features intact. See
   `tests/TayOs.Core.Tests/KeyedFeatureCollectionTests.cs` for collection behavior.
