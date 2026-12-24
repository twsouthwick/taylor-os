---
name: feature-chains
description: Add or change feature-host contexts, provider and decorator links, or keyed features for Taylor OS users, connected accounts, feeds, and saved weather places.
---

# Feature chains

Read [Feature hosts and feature chains](../../../DEVELOPER.md#feature-hosts-and-feature-chains).
Core defines `IFeatureContext<out THost>` (`Host`, `Services`) and
`IFeatureProvider<in TContext>` (`AddFeaturesAsync(context, ct)`). Plugins exposes
`IFeatureChain<TContext>.AddFeaturesAsync(context, ct)` and `tayOs.AddFeatureProvider<TContext, TProvider>(order: 0)`.

## Pick the context

Add a link, not a host, when the capability belongs to an existing host:

| Context | Host | Existing path until migration |
| --- | --- | --- |
| `IUserFeatureContext` | `ITayOsUser` | Migrated; the chain runs when the user scope opens |
| `IAccountFeatureContext` | `IConnectedAccount` | Migrated: the account chain builds keyed entries on the user |
| `IFeedFeatureContext` | `IFeedSource` | Migrated; News binds each source and adds followed ones to the user |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | Migrated; places build on the first `user.WeatherPlaces` read |

All four contexts have landed. Calendar capabilities stay on accounts;
weather place search stays a module service. Account rows already belong to providers: map an
internal `ProviderAccountRow` in the provider's schema through `IDbModelBuilderPlugin`, using
`ProviderAccountRow.Configure` for the common columns and connection foreign key. Register it with
`AddAccountProvider<TProvider, TRow>()`; `ProviderAccountStore<TRow>` handles protections and fences.
Add columns only for durable provider-specific state. `LoadAllAsync` reads one provider's grants in
one query; binding a loaded grant does not reread it. `ProviderRow<TRow>()` gives only the matching
provider's links their row; the context exposes no grant.

## Read accounts on a user

Use `user.Accounts` to enumerate and `user.Account(alias)` to look up a bound account. The platform
loads the owner's readable grants once per provider when the scope opens; the binder and its OAuth
settings aren't resolved if there are no readable grants. A later user link can use
`AddKeyed<IConnectedAccount>` to contribute an account or `SetKeyed<IConnectedAccount>` to replace one
without moving it. In a long-lived scope use `ReadAccountsAsync(ct)` or `ReadAccountAsync(alias, ct)`
to replace only invalidated bound accounts and reconcile newly added or removed aliases before reading.
`user.IsAccountProviderUnavailable(alias)` distinguishes a readable grant with no binding provider
from a missing or unreadable grant. `account.Access` is for display. Revision-fenced work uses
`IConnectedAccountRevisions.BindAsync(alias, revision, ct)` to bind from the matching stored grant,
not from a user entry. A changed revision is reported separately from a missing grant or unavailable
provider.

## Add an account provider

1. Implement `IAccountProvider` (its kind) and an internal `IFeatureProvider<IAccountFeatureContext>`
   link in the provider assembly. Register both from `Add<Provider>()`:
   `AddAccountProvider<TProvider, TRow>(...)`, `AddAccountScopes(...)` for each access area and the
   features it covers, and `AddFeatureProvider<IAccountFeatureContext, TLink>()` at order `0`.
2. In the link, return at once unless `context.ProviderRow<TRow>()` is the provider's own row. This
   lets fake and real providers sit side by side. Never branch on `context.Host.Provider.Id`.
3. Set each feature with `context.Bind<TFeature>(create)`, which sets it only when `Allows` permits it.
   Features capture `context.Tokens`, `context.Http`, `context.IsCurrentClient` and services from
   `context.Services`; read provider fields such as the provider account ID from the row.
4. Every feature the provider binds needs a scope request: the host's grant scope filter runs after
   every registered link and removes any covered feature the grant doesn't allow.
5. Test by running the chain over a fake `IAccountFeatureContext` whose `ProviderRow<TRow>()` returns a
   row of the provider's type, as `GoogleTestServices` and `MicrosoftTestServices` do.

## Override an account feature

Register a module link at a positive order with `AddFeatureProvider<IAccountFeatureContext, TLink>(order)`.
Read the provider's feature with `context.Host.Features.Get<T>()` and wrap or replace it, or call
`context.Deny<TFeature>()` to remove it and record the denial for `account.IsNotAllowed<T>()`.
`ProviderRow<TRow>()` matches only the row's exact type, so a module link can't read provider rows. Don't
check provider IDs; check the feature or the module's own state. The grant scope filter still removes a
covered feature the grant doesn't allow, and markers and uncovered features stay. Test with
`AddFeatureProvider` on the resolver's test builder, as `ConnectedAccountResolverTests` does.

## Feed links

- A feed provider registers `AddFeatureProvider<IFeedFeatureContext, TLink>()` at order 0, binds only
  the `Host.Kind` values it reads, and stands aside when `CredentialRequired` and `Credential` is null.
  Features capture the setup they need (owner, ID, kind, revision, credential, `FetchAsync`), never the
  context. When `IsPreview` is true, read and write no stored provider state.
- Decorators use a positive order. News marks paused and sign-in-required sources after the chain
  and removes their read features, so no link at any order makes those sources readable.
- Read followed sources with `user.Feeds` and `user.Feed(id)`; News's user link adds them with
  `AddKeyed` (through `features.AddFeed(source)`). Don't add a resolver service. After work that
  follows or unfollows sources in a long-lived scope, read with `user.ReadFeedsAsync(ct)` or
  `user.ReadFeedAsync(id, ct)`, which rebind only the feed entries through `IUserFeedRefresh` once the
  feed-source token fires. Accounts and weather places refresh their own entries the same way; never
  rebuild the whole user.
- Test a feed link with a fake `IFeedFeatureContext` run through `IFeatureChain<IFeedFeatureContext>`,
  or with `FeedSourceBinder` from a test scope; keep `FetchAsync`'s SSRF and credential checks.

## Weather place links

Bind a place feature (`IForecastFeature`, `IRadarFeature`, `IAlertFeature`) from the provider's
`IFeatureProvider<IWeatherPlaceFeatureContext>`, capturing only `Host.Latitude` and `Host.Longitude`.
Bind only where the provider can serve the place, using its own coverage check without a network
call; readers treat a missing radar or alert feature as not covered. Keep attribution on the feature,
as `IForecastFeature.Credit`. Place search stays `IWeatherPlaceSearch`. Read places through
`user.WeatherPlaces` (`ListAsync`, `GetAsync(id)`); they load lazily, are keyed by ID on
`user.Features`, and rebuild after the store publishes a place change. Test a link with
`WeatherTestServices.PlaceAsync` in `tests/TayOs.Weather.Tests`.

## Add a link

1. Implement `IFeatureProvider<TContext>` in the owning assembly. The link decides whether
   the host applies (for example by checking `context.Host.Provider`); shared code does not name providers.
2. Register the link from the owner's `Add` extension. Provider links use order `0`. Decorators
   use a positive order, retrieve the earlier feature, then wrap, replace or remove it. Ties use
   registration order and duplicate context/provider registrations keep the first order. The
   account grant scope filter runs last.
3. Change only `context.Host.Features`. Use scoped dependencies and pass cancellation through.
   Do not swap context inputs or put account grants, token sources or feed credentials on hosts.
   Keep commit-time grants, revision fences and approvals even when the feature is present.
4. Unit-test the link with a fake context, a feature collection, a test scope and fake inputs.
   Cover applicability and an absent prerequisite feature. Test a decorator over an earlier
   feature; use a real chain registration for ordering or scope behavior.

## Add or migrate a host

1. Add a host only for a distinct entity with its own capabilities and change lifetime. Keep the
   host and one `<Host>FeatureContext` interface in Core. The host exposes writable `Features` and a
   `ChangeToken`; the context exposes fixed setup inputs and the owning scope's `Services`.
2. Have the host creator construct the context and await `IFeatureChain<TContext>` in the owning
   scope before publishing the host. Do not do async binding in a DI factory. The user chain runs
   in `CreateUserScopeAsync`, the HTTP request middleware and the circuit handler; resolving
   `ITayOsUser` before then throws. Preserve owner isolation and rebuild invalidated entries in
   long-lived scopes.
3. For entries on a user, use `AddKeyed<T>`, `TryAddKeyed<T>`, `RemoveKeyed<T>`, `GetKeyed<T>` and
   `GetAll<T>` on `user.Features`. Keys are ordinal per type; use typed user accessors to hide storage
   details. Keep existing bindings until that host's migration, then remove the superseded APIs.
4. Test host creation with fake links and verify scope ownership, discovery through the right typed
   or keyed accessor, and refresh on the change token where applicable. Preserve negative tests for
   grant checks, approvals and feed SSRF policy. Update the guide and this skill for the migration.
