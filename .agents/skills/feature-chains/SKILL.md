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
| `IAccountFeatureContext` | `IConnectedAccount` | `AccountBinding`, `IAccountProvider.BindFeatures`, `IAccountFeaturePolicy`, and `IUserAccounts` resolution |
| `IFeedFeatureContext` | `IFeedSource` | `FeedBinding`, `IFeedProvider.CanRead` / `BindFeatures`, `FeedSourceBinder`, and `IUserFeeds` resolution |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | Migrated; places build on the first `user.WeatherPlaces` read |

`IUserFeatureContext` and `IWeatherPlaceFeatureContext` have landed. Do not assume the other
named contexts exist until their migration stories land. Calendar capabilities stay on accounts;
weather place search stays a module service. Account rows already belong to providers: map an
internal `ProviderAccountRow` in the provider's schema through `IDbModelBuilderPlugin`, using
`ProviderAccountRow.Configure` for the common columns and connection foreign key. Register it with
`AddAccountProvider<TProvider, TRow>()`; `ProviderAccountStore<TRow>` handles protections and fences.
Add columns only for durable provider-specific state. `LoadAllAsync` reads one provider's grants in
one query; binding a loaded grant does not reread it. When the account context migration lands,
`ProviderRow<TRow>()` gives only the matching provider's links their row; it replaces `Grant`.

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
   account grant filter runs last after the account migration.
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
