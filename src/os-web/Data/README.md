# Web database migrations

The web app applies EF Core migrations at startup under a PostgreSQL advisory lock that also
covers baseline inspection and reset, serializing concurrent startups. Runtime database
configuration comes from Aspire's `taylordb` reference; migration tooling uses
`TAYOS_DESIGN_CONNECTION_STRING` only to construct the design-time provider.

The migration bootstrap recognizes the exact legacy `EnsureCreated` table shape. If it finds that
schema without migration history, it discards the old global mailbox selections and prepared
approvals before applying the owner-scoped schema. Partial or mixed baselines are rejected before
any tables are dropped. Legacy records have no trustworthy owner and must not be adopted.
Hosted connections never import old device-code or MSAL caches. Deleting a mailbox account
removes its prepared approvals and jobs without affecting other owners.

## Dashboard sign-in

Configure the web process with these environment variables; app settings files and user secrets
are not read for app sign-in:

| Variable | Value |
|---|---|
| `TAYOS_OIDC_AUTHORITY` | HTTPS base URL for the provider's OpenID Connect discovery |
| `TAYOS_OIDC_ISSUER` | Exact `issuer` from discovery for the allowed tenant, including any path or trailing slash |
| `TAYOS_OIDC_CLIENT_ID` | Confidential web application's client ID and expected ID-token audience |
| `TAYOS_OIDC_CLIENT_SECRET` | Client credential injected by the deployment's secret manager |

Serve Taylor OS over HTTPS and register `https://<dashboard-host>/signin-oidc` as the callback.
Use a tenant-specific issuer, not a wildcard or a multi-tenant discovery placeholder. The app
uses the authorization code flow with PKCE and a secure, HTTP-only session cookie and never
stores tokens from app sign-in. If any OIDC setting is absent or invalid, the app starts with sign-in
and data surfaces disabled. The database and Data Protection prerequisites still apply.

The `app_users` migration adds a unique `(issuer, subject)` identity mapped to a new owner on
first sign-in. It does not attach existing rows to new users. Email, when present in the ID token,
is display metadata only. Browser reconnects require the same signed-in owner and a circuit
known to that server; if the server no longer recognizes the circuit, reload the dashboard.

Browser requests to the dashboard's live connection (`/_blazor`) must come from the dashboard's
own origin. If a reverse proxy changes the scheme, host, or port the app sees, set the optional
`TAYOS_DASHBOARD_ORIGINS` environment variable to a comma-separated list of the public HTTPS
origins, such as `https://dashboard.example`. Requests from any other origin, including a
`null` origin, are rejected with `403 Forbidden`.

## Connected Outlook and Gmail accounts

The **Accounts** tab uses separate confidential web OAuth registrations, independent of dashboard
sign-in. Configure the web process via environment variables (not appsettings, client-side
configuration, .NET user secrets, or the Accounts UI). Aspire forwards these optional environment
variables from its process; neither registration is required to start. Partial or invalid
configuration disables only that provider's Connect and Reconnect actions and logs the variable
names to check, not their values. Existing connections can still be removed.

| Variable | Value |
|---|---|
| `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` | Exact public HTTPS dashboard origin, including a non-default port if used; no subpath, query or fragment (e.g. `https://dashboard.example`) |
| `GRAPH_CLIENT_ID` | Microsoft Entra application (client) ID |
| `GRAPH_TENANT_ID` | Tenant GUID, `organizations`, `consumers`, or `common` |
| `GRAPH_AUTHORITY` | Alternative to `GRAPH_TENANT_ID`: `https://login.microsoftonline.com/<tenant>` in the public Microsoft cloud. If both are set, they must agree. |
| `GRAPH_CLIENT_SECRET` | Hosted Entra web application's confidential client secret **value** from the deployment secret manager |
| `GOOGLE_CLIENT_ID` | Google OAuth **Web application** client ID |
| `GOOGLE_CLIENT_SECRET` | Hosted Google web application's confidential client secret from the deployment secret manager |

Register the following exact redirect URIs, replacing `https://dashboard.example` with the
configured origin. The application rejects a different scheme, host, port or callback path.
Direct HTTPS works; if TLS is terminated upstream, ensure a trusted hosting/proxy configuration
restores the original HTTPS scheme and host in ASP.NET Core. Do not trust forwarded headers
from arbitrary clients. Exclude callback query strings from proxy and ingress logs.

| Registration | Redirect URI |
|---|---|
| Entra (**Web**, not SPA or public client) | `https://dashboard.example/auth/accounts/graph/callback` |
| Google (**Authorized redirect URIs**) | `https://dashboard.example/auth/accounts/google/callback` |

In Entra, match the authority to the registration's supported account types: a tenant GUID for
that organization's tenant, `organizations` for work/school accounts across tenants,
`consumers` for personal Microsoft accounts, or `common` for a registration allowing both work/school
and personal accounts. Use delegated `Mail.Read` and `Calendars.Read` plus the OpenID profile
and offline consent scopes, not application permissions. Your tenant's consent policy may
require an administrator to approve the app.

In Google Cloud, enable the Gmail API, configure the OAuth consent screen and declared scopes,
and choose Internal (eligible Workspace organizations only) or External. For External apps in
Testing, add test users; refresh tokens generally expire after seven days with Gmail scopes.
For public production use, `gmail.readonly` is a **restricted** scope: complete Google's
[restricted-scope verification](https://developers.google.com/workspace/gmail/api/auth/scopes),
including a security assessment when storing or transmitting restricted data as required by
Google. No Google Calendar or mailbox write scope is requested.

Consent uses authorization code + S256 PKCE, protected short-lived state, a correlation cookie,
and the same Taylor OS session on return. A stable subject from the provider's UserInfo API,
not email or display name, identifies a connection within the owner and provider. Microsoft
subjects are app-specific, so changing the Entra registration may require removing and adding
the old connections. Access/refresh tokens are encrypted in PostgreSQL with the key ring described
below; configure a managed certificate to keep them readable across restarts. A reconnect
must choose the original account and invalidates outstanding previews for just that connection.
Each preview records the connection revision and takes the owner lock when it is prepared and
confirmed. A preview from before a reconnect, including one that raced it, can't be confirmed.
Remove deletes the local connection and associated state without updating mail or calendar
objects or revoking the grant remotely. The Accounts tab links to the provider's consent
settings if the user wants to revoke access there too. Connecting an account enables read-only
Inbox sync (see [Inbox sync](#inbox-sync)); calendar jobs remain synthetic.

## Dashboard jobs

The dashboard uses the server-mapped `taylor-os-owner-id` claim to enqueue and observe jobs.
It does not seed jobs at sign-in. Mailbox jobs reference an owner-scoped connection alias;
deleting that connection removes its jobs. Payloads contain only server-created job input,
not delegated tokens, service instances, or circuit state. SyncInbox is the only real provider
handler (read-only, below). The dashboard's sample classification, cleanup preview, and
confirmed cleanup are synthetic; confirmation enqueues one dry run per completed preview and
never writes to a provider.

`JobRunner:MaxConcurrency` defaults to 1. Set it consistently across replicas; PostgreSQL
enforces the cap across active leases and only lets the oldest unfinished job in each owner
and connection lane run. A delayed retry blocks that lane. `JobRunner:PollInterval` defaults
to one second, `JobRunner:LeaseDuration` to 30 seconds, `JobRunner:MaxAttempts` to three, and
`JobRunner:RetryDelay` to five seconds (doubled on each transient retry, up to five minutes).
The in-process signal only wakes the worker and owner-matched dashboard subscribers;
both can catch up by reading PostgreSQL.

Handlers run in a new DI scope and should checkpoint completed steps along with their
partial results. Future Copilot handlers can inject their `AIAgent` into that scope and
pass the job cancellation token to agent calls ([#79](https://github.com/twsouthwick/taylor-os/issues/79)).
Check cancellation before each provider call. If recovery is safe,
resume from the persisted checkpoint and use the stable `ExecutionId` plus step identity
for downstream idempotency. A lease fences database updates, not remote calls. Only opt into replay for
reads and operations proven idempotent or safely checkpointed; otherwise expiry or an
ambiguous write requires reconciliation or a new preview. Authentication failures show
Reconnect rather than retrying automatically. Cancellation and failure retain saved
partial outcomes; a manual safe retry appends a new job at the end of the lane.

## Inbox sync

`SyncInbox` jobs read one owner's connected Inbox with Microsoft Graph message delta
(`Mail.Read`) or Gmail history (`gmail.readonly`) and store a local copy in `inbox_messages`,
with the cursor and freshness in `inbox_sync_states`. Both tables are keyed and filtered by
owner and cascade with the connection. The adapters only send GET requests to the mail APIs;
the only other call is the OAuth refresh-token grant when the access token is about to expire.
Taylor OS never moves, flags, labels, or marks mail.

All pages of a refresh are read first and applied in one transaction with the new cursor, so a
failed or cancelled refresh keeps the last good snapshot and cursor and records only the
failure. If the provider rejects a saved cursor, the job takes one new snapshot (Gmail keeps
the 500 most recent Inbox messages) that replaces the old one only if it completes. Provider
throttling and outages retry with the job backoff; a rejected grant shows Reconnect and pauses
scheduled sync until the account is reconnected.

`InboxSyncScheduler` only enqueues jobs: every `InboxSync:Interval` (default 15 minutes, at
least one minute) it queues one idempotent job for each connection that has no active sync and
no attempt within the interval. Set `InboxSync:ScheduleEnabled` to `false` to sync only on demand.

The Mail tab groups saved messages into **Needs you**, **Suggested cleanup**, and **Left alone**
with search, mailbox, unread and sort controls. **Mark handled** and **Undo** change only Taylor
OS state. Message text is untrusted provider data and is rendered as text.

`ClassifyMessages` output is limited to the attention values `None`, `Reply`, `TakeAction`,
`Verify`, `Read` and the suggestions `Keep`, `Archive`, `Delete`
(`MessageClassificationContract`). The model sees numbered refs and display text, never provider
IDs, and output with unknown refs or values is rejected. A classification is saved only if the
message content has not changed since it was read. The Copilot-backed handler is wired through
`IAgentFactory` ([#79](https://github.com/twsouthwick/taylor-os/issues/79)); until then the
dashboard's classification job stays synthetic.

## Data Protection keys

Outside Development, startup requires `DataProtection:CertificatePath` (environment variable
`DataProtection__CertificatePath`) pointing to an independently managed PKCS#12/PFX certificate
with an RSA private key. Set `DataProtection__CertificatePassword` from protected configuration if
the file requires a password. Keep the PFX outside PostgreSQL and out of source control, and give
each web replica access to the same certificate. Retain the certificate for as long as its
protected payloads must be readable. With a certificate, the PostgreSQL key ring stores only
wrapped key material. Development without a configured certificate uses in-memory keys that
are lost on restart; it never writes unencrypted keys to PostgreSQL.

The persistence integration tests use only synthetic data and a disposable loopback PostgreSQL
instance; see `src/os-web.Tests/README.md`.
