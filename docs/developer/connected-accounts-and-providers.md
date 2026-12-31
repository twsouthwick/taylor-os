# Connected accounts and providers

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Account hosts and keyed entries

The host's user link loads the owner's grants through the user's account stores, in one query per
registered provider, and binds readable grants under their aliases. `user.Accounts` lists them and `user.Account(alias)` looks up
one. In a long-lived scope, `await user.ReadAccountsAsync(ct)` or
`await user.ReadAccountAsync(alias, ct)` reconciles changed, added or removed entries before reading.
User links own entries they replace or remove; use an account-chain decorator for a customization
that should be applied on each rebind. A readable grant with no binding provider is tracked
separately (`user.IsAccountProviderUnavailable(alias)`), so it can still be disconnected.

An account provider's link uses `context.ProviderRow<TRow>()`, which matches only the exact row
type, not a base type. The row type is internal to the owning provider. `context.Bind<T>(create)`
binds only when `Allows` permits it. Register an OAuth scope request or a credential access area
for each grant-covered feature.
The host's grant-requirements link records missing grants in `AccountFeatureGrantRequirements`.
The grant scope policy awaits `next()` and then removes only covered features that the grant
doesn't allow, leaving markers and uncovered features intact.

### Server credential accounts

Implement `ICredentialAccountProvider` and register it with
`AddCredentialAccountProvider<TProvider, TRow>(kind, fields)`. The Settings Accounts forms render
the declared fields and send their values in an antiforgery-protected POST. Declare an address as
a secret field if even its URL is sensitive. `Validate` returns an address and optional HTTP
Authorization header; `VerifyAsync` must check the selected access with a successful read using
the supplied client before returning a stable, non-secret identity and safe default display name. Don't include input or
upstream response text in errors. The host displays only the normalized server origin. A field's
optional `Help` text is shown with it, so a provider can explain, for example, that its server needs an
app-specific password without the shared form naming a vendor.
Set `requireExplicitAccessSelection: true` at registration to start new connections with no access
selected, including when a pane asks for access. Credential updates keep the saved selection.
Use `AddCredentialGrantArea` when Connections can save a grant before that area has a working
feature; these grants aren't offered by pane setup. A credential provider can bind
`ICredentialConnectionCheck` to use the saved account client when the owner selects **Check
connection** in Accounts. Binding the feature must not probe the server.

If the server reads the credential from a header other than Authorization, such as an API-key header, return
that header's name from `CredentialHeader`. The host then sends the credential's value under that
name on every verification, exchange and runtime request instead of the Authorization header. The value must
be a single HTTP token. The host refuses reserved, hop-by-hop, cookie, proxy and forwarding header names, and
keeps the value out of telemetry and logs. Never put a credential in the query string.

Derive the provider's internal row from `CredentialAccountRow` and use `ProviderAccountRow.Configure`
in that provider's schema. `ProviderAccountStore<TRow>` protects the entire address and credential
under the owner, provider and account identity. Renewal resets the reconnect marker and advances
the same grant revision that jobs check. Register each feature with `AddCredentialAccountAccess`
and bind it from `context.Http`, not `context.Tokens`. The host keeps authentication on the
account's origin and bounds response size and request time. The default transport uses public
HTTPS and follows checked, same-origin redirects for GET, HEAD and WebDAV PROPFIND. For
[operator-allowed private networks](../../deploy/OPERATIONS.md#private-credential-accounts),
the host confirms and stores one IP with the protected credential, and never follows redirects.
Exchange, verification and access-token requests use the same pinned address. Providers do not
set the pin or implement their own DNS or TLS policy. A 401 for a saved credential marks that
revision for a credential update and raises `ReconnectRequired`; it does not remove the
connection. A 403 is returned to the provider to interpret because it can mean valid credentials
lack access to just one resource.

If the server's API is a WebSocket that authenticates with a first message, capture
`ICredentialSocketConnector` from `context.Host.Features` while your link runs; the host exposes it
only to credential accounts during binding, not to token-source providers. `OpenAsync` takes a path
relative to the account's address and uses the same transport, pin and origin checks, with `ws` or
`wss` derived from the address. The upgrade carries no credential. `SendCredentialJsonAsync` has the
host add the stored secret (the Authorization parameter without its scheme, or the custom header's
value) as a named property of a JSON object, so the provider never sees it; any received message that
repeats the secret is refused, and every send rechecks the connection. Each socket has one 20-second
total deadline and a 1 MiB cap on each message. A 401 on the upgrade marks the revision for a
credential update, as for HTTP, and a 429 raises `Throttled`.

Implement `ICredentialAccountExchange` when the submitted password must be exchanged at setup.
Return only the credential issued by the server, never the password. Use
`ICredentialAccountTokenSource` when a saved key must be exchanged for a short-lived authorization
header. The host caches that header encrypted in memory per owner, account and grant revision,
then requests a new one when it expires. A rejected short-lived token is evicted without replaying
the request; rejection of the saved key during exchange instead marks the account for a key update.
Exchange clients allow same-origin HTTPS GET, HEAD and POST; POST responses cannot redirect.
Verification still uses a separate, read-only client.

Set `ServerAccountCredential.ExpiresAtUtc` when the saved credential itself expires, or return
expiry with an accepted or confirmation result if verification discovers it. Settings
shows the days remaining and an **Update key** action; an expired key cannot make requests.
Static, non-expiring key providers can opt into that label with `UsesKey`. Override `CheckAsync`
to refuse over-privileged keys or require confirmation after a successful read. Return only
provider-authored, non-secret explanation text. Override `RefuseInput` to refuse a recognizable key
type the provider can't use, before `Validate` and before anything is resolved or sent; the host shows
its fixed reason the same way. GitHub's personal access token kind refuses fine-grained tokens this
way, and its `CheckAsync` refuses a token whose `X-OAuth-Scopes` don't cover every selected area,
naming the missing scopes. Confirmation saves the exact verified credential
and access selection; it expires after five minutes and is bound to the initiating owner session
and grant revision. No submitted fields are rendered in the confirmation form.

## Connected accounts and features

See [account hosts and keyed entries](#account-hosts-and-keyed-entries) for binding, scope
filtering and the user read APIs.

A connected account is an `IConnectedAccount` (`src/TayOs.Core/Services/ConnectedAccounts.cs`): its
owner-scoped `Alias`, its `Provider` (an `AccountProviderKind` with the stored ID and display label),
its `DisplayName` and an `IFeatureCollection Features` that its feature chain built. It never exposes
the grant, tokens or HTTP client. Core uses the
`Microsoft.Extensions.Features` package for the collection (its types are in the
`Microsoft.AspNetCore.Http.Features` namespace) and doesn't reference the ASP.NET Core framework.

`IConnectedAccount` derives from `IFeatureHost` (`Features` and `ChangeToken`). Use the standard
collection API: `Features.Get<T>()` returns the bound implementation or null, and
`Features.GetRequiredFeature<T>()` throws `InvalidOperationException` when it's missing. The public feature contracts live in Core:
`TayOs.Mail` (`IInboxChangesFeature`, `IMailFoldersFeature`, `IConversationFeature`, `IMessageBodyFeature`, `IRawMessageFeature`,
`IMessageLinkFeature`, `IMailMoveFeature` and the records they use) and `TayOs.Calendar` (`ICalendarReadFeature`, `ICalendarWriteFeature`). The
provider contracts are in `TayOs.Accounts`: `IAccountProvider`, `IAccountFeatureContext` and its `Bind` and
`Deny` helpers, `IAccessTokenSource`, `DelegatedTokens`, `AccountGrant`, `ProviderAccount` and
`AccountProviderRegistration`. Provider implementations reference the `TayOs.Plugins` SDK, which
references Core; neither the host nor tests need access to a provider's internals.

Each account provider owns its grant rows, such as `google.accounts` and `microsoft.accounts`.
Each row points to the platform's `account_connections` by `(OwnerId, Alias)`; module tables still point
to that same connection. The shared `ProviderAccountStore<TRow>` handles owner locking, reconnect
matching, ciphertext protection, revision-fenced refresh and removal. Stores are features on the user,
not DI services: a platform user link that runs before every other user link adds `IUserAccountStores`,
which creates each provider's store for the user it is handed on first use. Read one with
`user.AccountStore(provider)` or, for a credential provider, `user.CredentialAccountStore(provider)`; the
store reads the user's ID and `user.Data`, never an ambient current user. `LoadAllAsync(ct)` loads and
decrypts the owner's grants in one query for that provider. The binder accepts those grants without querying the store again.
`IConnectedAccountState` concatenates provider projections into a composable query for modules;
they get access, revision and cache generation, but not tokens. The migration from the old shared
table removes the legacy connections and their dependent rows rather than copying grants; users
reconnect their accounts.

`account.Access` describes the granted access for display, not authorization.
Jobs that fence their work on a revision use
`user.BindAccountAsync(alias, revision, ct)` instead of the scope's keyed entry. It reads
the matching stored grant, then passes it to `IConnectedAccountBinder` without another grant query.
It reports a changed revision separately from a missing grant or unavailable provider. The scope and
job paths both use the same platform account chain and its scope filter. For admission checks,
`user.ReadAccountRevisionAsync<TFeature>(alias, ct)` returns the current stored revision only if
the account binds the required feature.

Read a feature with
`account.Inbox`, `account.Conversations`, `account.MessageLink`, `account.Calendar`,
`account.CalendarWrites` or `account.Cleanup`, which return null when the account doesn't have it,
and `account.Features.Get<T>()` for others. Use `GetRequiredFeature<T>()` only where a missing
feature is a bug. Where it's expected, check for null and explain the failure from the state that
decides it. For example, `CalendarChangeJobHandler` asks the owner to add calendar write access when a component
registered calendar write scopes that the grant doesn't allow, and otherwise reports that the
provider's calendars can't be changed. A feature's presence is a snapshot, not an authorization
check: keep the commit-time checks, such as the Mail module's check of the grant revision, write access and confirmed preview before a move.

In **Connections**, choose **+ Add connection → Connect an account** or use the Accounts group's
**Connect an account** shortcut. Both open the provider and access chooser at `/connections/accounts/add`, the
same destination as **Connect an account** on Today. A feature pane can contribute typed read-access
guidance through `IPaneView.AccountSetup` and link to it with `AccountSetupLinks` using its pane ID.
Contextual setup lists only providers that support the read access, suggests only that
access for a new connection, and offers eligible existing accounts' **Change access** first.
Registered providers without server configuration appear as unavailable. The optional return path must match a
registered dashboard route; Cancel otherwise returns to Connections. A successful connection started from the
chooser opens the saved account in Connections with its OAuth or credential confirmation. Other setup paths
keep their existing return links.
Mail, Calendar and Tasks offer full, read-only, or off where supported, with exact scope names under
**Technical details**. Generic new connections start with supported access selected except for Tasks,
which is opt-in.
**Change access** uses the same chooser
with the stored grant. Both start OAuth through an antiforgery-protected POST.
The callback records only the selected access that the token response grants. If `scope` is omitted,
the OAuth request stands in for the response. A write scope includes read in its own area. Earlier
provider consent never expands a narrower selection. Replacing a grant invalidates previews and prepared
operations bound to its previous revision. The provider's app permissions page handles revoking its consent separately.

Each provider implements `IAccountProvider`: `GoogleAccountProvider` lives in `src/Providers/TayOs.Provider.Google`,
while `GraphAccountProvider` lives in `src/Providers/TayOs.Provider.Microsoft`. A provider owns its kind and label, and its
account link (`GoogleAccountFeatures` or `GraphAccountFeatures`) adds the features one account has. The
bound collection is the only record of what an account can do; there's no separate list of supported
features. Its static `ReadConfiguration` builds an
`AccountProviderRegistration` (client, authorization, token and user info endpoints, sign-in scopes and
extra authorization parameters) from its environment variables. Providers never run OAuth: the host's
`ConnectedAccountOAuthHandler` maps the registration onto `OAuthOptions` and runs the PKCE code
exchange and user info read, and `DelegatedTokenRefresher` refreshes tokens from the same record.
Refreshes serialize by owner and connection across replicas, without holding the owner row lock
while calling the provider. A waiting or rejected attempt re-reads the protected grant and uses
the newer usable tokens when the connection revision still matches. Only
the host uses the ASP.NET Core OAuth types. The host enables each account provider only when its OAuth
settings and the callback origin are valid.

By default the host reads OpenID Connect user info and requires a stable `sub`. For a different
profile format, set `AccountProviderRegistration.Profile` to an `OAuthAccountProfile`. Its parser
receives the token JSON and, if `Endpoint` is set, the profile JSON. In that mode the legacy
`UserInfoEndpoint` is ignored. The host makes a bounded GET to the registered absolute HTTPS
endpoint with the bearer access token and no redirects; `Headers` are applied only to that request,
and authentication and routing headers are reserved. With no endpoint, the parser reads only the
token response. Return `null` if the provider identity is unavailable or invalid. IDs must be stable
and 1–255 non-space printable ASCII characters; use a mutable login or name only for display.
The JSON is sensitive and must not be retained, logged or included in the returned profile or errors.

Set `GrantedScopeDelimiter` if the token response reports scopes with a delimiter other than space.
This changes neither authorization request scopes nor the existing fallback for an omitted `scope`.
The host still requires a refresh token and a positive `expires_in` before it resolves a profile or
saves a grant.

Messages take their names from the account's `AccountProviderKind`: `Label` for the account,
`CalendarLabel` for its calendar and `Service` for the company behind its APIs. Don't branch on the
provider ID.

### Adding a provider assembly

In **Connections**, owners manage a provider in the group that uses it. Set
`IntegrationProvider.RequiresSetup` only for services that need a separate opt-in. Their detail can
show additional keyed `IIntegrationProviderFeatures`, including features that must be resumed.
These switches do not change connected-account permissions, credentials or server configuration.

Use the [provider feature API quick reference](features-and-chains.md#provider-feature-api-quick-reference)
to choose and register a link for your host.

Create the provider as a class library referencing `TayOs.Core` and `TayOs.Plugins`
(plus any necessary provider SDK packages). Put it in `src/Providers/` and name it `TayOs.Provider.<Source>` when it serves one module,
or `TayOs.Provider.<Vendor>` when it serves several modules through a connected account; see
[assembly layering](architecture.md#assembly-layering). It implements contracts from Core, never from its module. Do not reference the web host, other providers or the
ASP.NET Core framework, and do not add friend assemblies. Keep implementation types internal;
only the `ITayOsBuilder` extension class and any public options should be exposed.

Implement `IAccountProvider` and an internal `IFeatureProvider<IAccountFeatureContext>` link for a
connected account, or an internal `IFeatureProvider<IFeedFeatureContext>` link for a feed source (see
[feed sources and RSS state](data-and-persistence.md#feed-sources-and-rss-state)). Bind Core feature contracts for the
capabilities the source and its grant allow. An account provider
returns `AccountProviderRegistration` data if it uses OAuth (which `os-web` alone runs);
otherwise see [server credential accounts](#server-credential-accounts). For plugin-owned persistence,
implement and register an `IDbModelBuilderPlugin` as described in [database model plugins](data-and-persistence.md#database-model-plugins).
For connected accounts, derive an internal `ProviderAccountRow` and configure it with
`ProviderAccountRow.Configure` in the provider's schema. Register it with
`AddAccountProvider<TProvider, TRow>()` to use the shared `ProviderAccountStore<TRow>` and register
the provider's state projection. Add a column to `TRow` only for durable state specific to that
provider, not common grant or connection fields. Scaffold its migrations in `TayOs.Data.Postgres`.
Expose `Add<Provider>()` on `ITayOsBuilder` and add it to the host's `builder.TayOs` composition.
Add the project to `TayOsProviderProjects` with its package allowlist in `Directory.Build.targets`,
add its entry point to `ProviderBoundaryTests`, and cover startup with the new provider on its own.

Calendar code uses two features.
`ICalendarReadFeature` reads the account's calendars (`ProviderCalendar`) for a window; both providers
bind it when the grant includes calendar access. It renews an expiring token, refreshes a rejected one
once and reads again, and reports an unreadable token response as `CalendarPayloadException`.
`ICalendarWriteFeature` previews and applies reviewed calendar changes. Only Outlook binds it
(`GraphCalendarWriteFeature`), when the stored account access includes the registered `Calendars.ReadWrite`
scope. Provider failures throw
`AccountProviderException` with an `AccountProviderFailure`, for mail and calendar alike.

Mail code uses seven features. Both providers bind `IInboxChangesFeature` (Graph
delta or Gmail history from a cursor, read by `SyncInboxJobHandler`), `IMailFoldersFeature` (the folder tree, as Outlook
mail folders or Gmail labels nested by `/`, and one folder's changes from its own cursor: Graph delta per folder or Gmail
history filtered by label), `IConversationFeature`
(whole conversations for Inbox triage), `IMessageBodyFeature` (one message's text body, without its conversation or
attachments, for full emails in The Today Paper) and `IRawMessageFeature` (one message's MIME bytes, capped in size, which
`IOneClickUnsubscribeVerifier` in `TayOs.Mail` checks for a DKIM signature over the one-click unsubscribe headers)
when the grant includes mail. A conversation that can't be read
in full throws `AccountProviderException` with `Incomplete`, which triage records as that thread's error. The owner
chooses folders to sync beyond the Inbox in each mail-enabled account card's **Folders** section. The picker saves each
folder independently through Core's `IMailFolderSelection`, reveals saved selections, and fetches other children on
expand when the provider lists one level at a time. Gmail supplies the entire label tree in one read, so its name filter
also finds children of unopened branches. For Outlook, the filter searches folders already loaded in the tree.
The Inbox is always synced and existing accounts
stay Inbox-only until folders are chosen. Each Inbox sync then syncs every watched folder from its own
cursor into `mail.folder_messages`, recording a folder's failure on its `mail.watched_folders` row. Unwatching a folder
removes its saved memberships. The shared mail index gives each message one row for classification, triage, Needs you,
briefings and cleanup. Inbox membership takes precedence; otherwise a message has one watched source even when Gmail
shows it under several labels. When the source changes, its content version changes so old triage and approvals
can't authorize a move from another folder. A removal reported before its destination is synced hides the row until
the folder pass can resolve the move without losing the owner's state. Gmail Trash and Spam are outside all synced
folders, even if the message still carries a watched label.

After the watched folders, each sync reads the Sent folder (the provider's `IMailFoldersFeature.SentFolderId`: Gmail
`SENT`, Outlook `sentitems`) from its own cursor in `mail.sent_sync_states` into `mail.sent_messages`. Sent rows only
complete conversation threads: they never join `mail.inbox_messages`, so triage, Needs you, briefings and cleanup keep
their Inbox and watched-folder scope. The sync then reads up to 50 missing bodies, newest first, through
`IMessageBodyFeature` into `mail.message_bodies`: one protected plain-text body (at most 100,000 characters) per
owner, mailbox and provider message ID, whatever folders or labels the message is in, with a `Saved`, `Failed` or
`NotFound` status. Failed reads are retried at most three times, an hour apart. A network failure counts as a failed read
and, like a throttled read, stops the batch until the next sync. Every read is checked against the sync's grant revision and job lease, and a body is saved only if its
message is still in the Inbox, a watched folder or Sent. Each transaction that removes messages (Inbox, folder and Sent
sync, unwatching, handoffs and cleanup moves) purges bodies whose message is no longer in any of them; account removal
cascades, and hourly retention deletes bodies of accounts that can no longer read mail. `IMessageThreadSource` groups
Inbox, watched-folder and Sent messages by provider conversation ID within a mailbox (a message without one is its own
thread). Only `ReadThreadAsync` loads bodies, into `ThreadMessage.Body` and `BodyState`; `ThreadMessage.Text` stays the
bounded preview that the Messages digest sends to AI, so bodies never reach prompts. Never log bodies or render them
as markup. `IMailMoveFeature` moves one
confirmed message for cleanup. It's bound only when the account has move mail access and the
provider's `IMailboxCleanupWriter` is registered under its
provider ID. `ApplyCleanupPlanJobHandler` passes its approval check as the move's `authorize`
callback, so the plan, lease and grant are rechecked before the write. A cleanup preview names the expected source;
Outlook moves through that folder's message endpoint. Gmail checks source label membership before removing just
that label for archive or moving the message to Trash. Gmail's check and write are separate requests. A message
missing from its expected folder is skipped. Each cleanup preview (Mail, briefing or agent) runs the verifier
on its newest deleted message per group and stores only the
verified endpoint, protected per mailbox. The owner's per-group unsubscribe choice is off by default
and part of the confirmation digest; apply sends it through `IOneClickUnsubscribeSender` before the
group's message moves, saving a write receipt before and after the request. Both providers bind
`IMessageLinkFeature`, which the Mail pane uses to link to the original message.

Provider extensions compose at three levels:

1. **App:** Expose an extension block on `ITayOsBuilder` and call it at startup, for example
   `builder.TayOs.AddMicrosoft().AddGoogle().AddRss()`. `builder.TayOs` wraps the `IHostApplicationBuilder` and
   doesn't register services on read. Inside the extension, use `AddAccountProvider<TProvider, TRow>` with the kind
   and configuration reader, `AddFeatureProvider<IAccountFeatureContext, TLink>()` for the provider's account link, `AddAccountScopes` to register each read or write area's scopes and the features that use them, and
   `AddProviderHttpClient` to have the host apply its outbound read policy to a named client. Modules
   register additional labeled single-bit areas with `AddAccountAccessArea`; keep their persisted values stable
   and distinct. Providers with a special returned-scope format register an `AddAccountScopeNormalizer`
   callback. The host only counts grants inside the current selection.
   Feed providers register their link with `AddFeatureProvider<IFeedFeatureContext, TLink>()` and can
   register their own database model plugins.
2. **User:** The platform builds an `ITayOsUser` from the current owner when each user scope, request
   or circuit binds its owner (see [Current user and persistence](data-and-persistence.md#current-user-and-persistence)). Add
   or change user features with an `IFeatureProvider<IUserFeatureContext>` link registered through
   `AddFeatureProvider<IUserFeatureContext, T>()`; the user's `Features` is writable, so a later link can
   replace or remove what an earlier one set. The platform link exposes the user's accounts
   (`user.Accounts`, `user.Account(alias)`, and the refresh-aware `ReadAccountsAsync` and
   `ReadAccountAsync` accessors). News's link adds the owner's feed
   sources as keyed entries (`user.Feeds` and `user.Feed(id)`). The user's one-shot change token
   observes both account and feed changes.
3. **Account:** Implement the provider's account link. Return at once unless
   `context.ProviderRow<TRow>()` is the provider's own row, then set each feature with
   `context.Bind<TFeature>(create)`, which sets it only when the grant allows it. Features capture the
   context's `Tokens` and `Http` and the public services from `context.Services`, such as `IHtmlToText`
   for message bodies. Keep implementation types internal and test through the builder, the chain and
   bound features.

To add a feature:

1. Define its public interface in Core (`TayOs.Mail`, `TayOs.Calendar` or a new area). Its methods
   take no `HttpClient` or access token; the implementation gets them from the `IAccountFeatureContext`.
2. In the owning module, register a stable string ID, label and help text with
   `AddAccountAccessArea(new("example.read", "Read examples", "See saved examples."))`.
   Use `WriteId` to pair a read definition with a separately registered write definition. IDs are
   compared ordinally and persisted; don't rename or reuse them.
   A provider maps the ID to capabilities with `AddAccountScopes(provider, id, scopes, typeof(TFeature))`
   or `AddCredentialAccountAccess(provider, id, typeof(TFeature))`. A standalone mapping can set
   `includesWriteAccess: true` to warn owners when the provider's grant also permits writes.
3. In each provider that supports it, set it from the provider's account link with
   `context.Bind<TFeature>(create)`.
4. Add binding cases to `tests/os-web.Tests/Unit/ConnectedAccountResolverTests.cs`. Cover both an
   allowed grant and a missing scope or setting; don't treat a bound feature as permission.

## Microsoft Graph requests

Outlook mail, calendar and Microsoft To Do requests use the official Microsoft Graph .NET SDK through
`GraphSdkSession` in `src/Providers/TayOs.Provider.Microsoft`. It wraps the caller's typed
`HttpClient` with one connected-account grant, sends the grant only to `https://graph.microsoft.com`,
adds no SDK retry or redirect middleware, and fails a claims challenge instead of re-sending the
request. Build requests with the SDK's v1.0 request builders. Send a provider continuation link
with `GraphSdkSession.Get` only after checking it with `IsGraphEndpoint`. `SendAsync` returns typed
results with the raw JSON root. `SendRawAsync` returns the response so an adapter can keep its own
status mapping and JSON validation. SDK types stay in `TayOs.Provider.Microsoft`, out of the host, Core, Data and Panes.
Token refresh and the OIDC userinfo lookup are part of the OAuth flow and don't use the SDK.

Microsoft To Do reads follow `/me/todo` continuation links only on the original collection path.
A prepared write uses the Tasks module's owner-lock grant and revision fence and sends one request
without retries. Edits and completion changes use the stored Graph ETag and only send changed
fields. Task notes are plain text in Taylor OS; Graph receives edited notes as encoded HTML.

Calendar paging follows the full Graph continuation URL unchanged after validating its host and
collection path. Path and loop checks compare each path segment in a canonical escaping, so `=` and
`%3D` in an ID match but an escaped `/` can't add a segment. A rejected link is logged with the failed
check and the full link and request URLs, including IDs and query values, with only URL credentials
removed. Tokens are never logged.

## Gmail, Google Calendar and Google Tasks requests

Gmail, Google Calendar and Google Tasks requests use the official Gmail v1, Calendar v3 and Tasks v1 .NET clients through
`GoogleSdkSession` in `src/Providers/TayOs.Provider.Google`. Build each request with the SDK's
request builders and decode responses into its models, but send it with `SendRawAsync` or
`GetAsync`, which send it once through the caller's typed `HttpClient` with one connected-account
grant, only to `gmail.googleapis.com`, `tasks.googleapis.com` or `www.googleapis.com`. The SDK's own transport, with its
retries, back-off, redirects and credential refresh, refuses to send, so a write can't be replayed.
`GetAsync` keeps the Inbox readers' status mapping and returns the provider's error text for the
adapter's own failure mapping. An unreadable success throws `GooglePayloadException`. SDK types
stay in `TayOs.Provider.Google`, out of the host, Core, Data and Panes. The host supplies the HTTP transport
and the shared HTML-to-text converter. Token refresh and the OIDC userinfo lookup are
part of the OAuth flow and don't use the SDK.
