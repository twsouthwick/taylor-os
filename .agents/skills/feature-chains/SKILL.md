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
| `IFeedFeatureContext` | `IFeedSource` | Migrated; News binds each source and adds followed ones to the user |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | Global `IWeatherProvider`, `IRadarProvider` and `IAlertProvider`; not yet a place feature host |

`IUserFeatureContext` and `IFeedFeatureContext` have landed. Do not assume the other two named
contexts exist until their migration stories land. Calendar capabilities stay on accounts;
weather place search stays a module service. Account rows already belong to providers: map an
internal `ProviderAccountRow` in the provider's schema through `IDbModelBuilderPlugin`, using
`ProviderAccountRow.Configure` for the common columns and connection foreign key. Register it with
`AddAccountProvider<TProvider, TRow>()`; `ProviderAccountStore<TRow>` handles protections and fences.
Add columns only for durable provider-specific state. `LoadAllAsync` reads one provider's grants in
one query; binding a loaded grant does not reread it. When the account context migration lands,
`ProviderRow<TRow>()` gives only the matching provider's links their row; it replaces `Grant`.

## Feed links

- A feed provider registers `AddFeatureProvider<IFeedFeatureContext, TLink>()` at order 0, binds only
  the `Host.Kind` values it reads, and stands aside when `CredentialRequired` and `Credential` is null.
  Features capture the setup they need (owner, ID, kind, revision, credential, `FetchAsync`), never the
  context. When `IsPreview` is true, read and write no stored provider state.
- Decorators use a positive order. News's paused and sign-in-required marker links run at
  `int.MaxValue` and remove read features, so a decorator never makes those sources readable.
- Read followed sources with `user.Feeds` and `user.Feed(id)`; News's user link adds them with
  `AddKeyed` (through `features.AddFeed(source)`). Don't add a resolver service. After work that
  follows or unfollows sources in a long-lived scope, call `ITayOsUserRefresh.RefreshAsync`; the
  circuit already does before each inbound activity once the user's change token fires.
- Test a feed link with a fake `IFeedFeatureContext` run through `IFeatureChain<IFeedFeatureContext>`,
  or with `FeedSourceBinder` from a test scope; keep `FetchAsync`'s SSRF and credential checks.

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
