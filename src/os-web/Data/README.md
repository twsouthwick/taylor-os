# Web database migrations

[`TayOs.Data`](../../TayOs.Data) owns the provider-neutral EF model, owner-scoped stores and protected persistence.
[`TayOs.Data.Postgres`](../../TayOs.Data.Postgres) owns PostgreSQL operations and migrations.
[`TayOs.Jobs`](../../TayOs.Jobs) owns the durable queue, job worker and
`jobs` schema model. `os-web` selects PostgreSQL with `AddPostgres()`, runs startup migrations before serving requests,
and activates the job worker and schedulers. The host owns shared Redis/HybridCache wiring and
composes the separate provider assemblies; `TayOs.AppHost` supplies resources and connection
references. Neither `TayOs.Panes` nor Core should reference Data.

Open user data through the handed user's `Data` feature. It applies the same owner each time
it opens a context; dispose that context at the end of the operation, not the Blazor
circuit. EF filters reads by owner and stamps unset owner IDs on inserts. It rejects owner changes
and checks the owner in tracked updates and deletes, even for tables whose primary key omits it.
Call `db.LockUserAsync(ct)` inside a transaction to serialize with other changes under the current
owner's row lock. It throws `OwnerMissingException` if that row is gone.

The raw EF factory is reserved for startup migrations, sign-in before a local owner is known, the
shared data protection key ring, system job operations, and system retention.
`TayOs.Jobs` implements the handed user's `JobQueue` for admission, listing, cancellation, and retry.
Claim, scheduling, lease renewal, checkpointing, and finalization use an explicit system scope.
The worker opens the job owner's user around the handler, which reads it from `JobContext.User`.
User feature links construct stores with `user.Data` or the handed user, not an owner ID or
ambient DI. Plugin stores, such as the `TayOs.Mail` module's, use the same owner filters
through their own context.

Mail data (the synced Inbox, triage, briefings, cleanup plans, prepared mailbox operations,
digests and embeddings) lives in the `TayOs.Mail` module's `mail` schema, with its own
migrations in `TayOs.Data.Postgres`. Platform tables never reference it; the module removes its rows through the
platform's account and job hooks. Raw SQL in the module names its tables with the `mail.` prefix.

`DatabaseMigrator`, an `IHostedLifecycleService` registered ahead of every other hosted service,
brings the schema up to date in `StartingAsync`, so the job worker, schedulers, retention and
Kestrel don't start until it finishes. It applies the platform migrations from
`src/TayOs.Data.Postgres/Persistence/Migrations`, then each registered `IDatabaseMigration` contribution in
dependency order, all under one PostgreSQL advisory lock so instances that start together take
turns. It logs each migration it applies. If anything fails, the host stops and nothing runs
against the old schema. Runtime database configuration comes from Aspire's `taylordb` reference;
scaffolding and model checks don't connect. For tooling that needs to connect, the platform factory
reads `TAYOS_DESIGN_CONNECTION_STRING`; plugin contexts use the startup host's `ConnectionStrings:taylordb`.

The platform and each plugin start from their own `InitialCreate` migration and append migrations
for later changes. Drop and recreate any database created before these baselines; there is no
in-place upgrade. See [adding migrations](../../../docs/developer/data-and-persistence.md#adding-migrations). The web app never
reads or migrates the canvas DPAPI/SQLite database. Reconnect in the web
Accounts tab: hosted connections never import old device-code or MSAL caches. A mailbox choice
explicitly saved in the web app is restored for that owner on the next sign-in.

The schema requires PostgreSQL with pgvector installed (the AppHost and
self-hosted Compose use `pgvector/pgvector:pg18`). The Mail migration creates the `vector` extension;
the Mail module's `mail.message_embeddings` holds owner/connection/message-keyed rows that
cascade with Inbox messages, with a partial HNSW
cosine index for 1536-dimensional vectors. Other dimensions use exact search. A configured
embedding model and its dimensions are stored with each row; changing either triggers
regeneration on the next sync. Without `EMBEDDINGS_DIMENSIONS`, unchanged messages are also
regenerated so a provider-side dimension change cannot leave stale vectors. See
[embedding configuration](../../../docs/developer/development.md#configure-optional-integrations).

Automatic Inbox triage stores versioned consent and sweep progress per owner, mailbox and grant
in `mail.inbox_triage_states`. When the disclosure changes, automatic triage pauses until the
owner accepts the new version for that mailbox. The durable job payload contains the consent
generation, not mail text. Consent is rechecked before provider reads, Copilot dispatch and
publication, so work under a previous consent stops at the next check. A worker commits a thread's
results and its sweep cursor together under the owner and job lease locks. Protected summaries,
categories and suggested actions live on the corresponding `inbox_messages` rows; protected user
corrections live with the mailbox's triage state. Requiring renewed consent does not remove the
saved briefing. Results for messages that leave the synced Inbox and watched folders are removed
with those rows; removing the connection also deletes its triage state.

Triage sends folder names and readable text from entire accessible conversations to the configured
Copilot service, including sent or archived messages in the same thread, with sender, subject and time.
It does not send attachments, load images or follow links. Separately, Inbox sync stores protected
full plain-text bodies for Inbox, Sent and watched folders in `mail.message_bodies`. That storage
does not depend on triage consent and is not a Copilot session journal.

## News subscriptions

`news.subscriptions` stores feed URLs, display names, site links, optional groups, pause state,
the last successful refresh, HTTP validators, content hash and latest source error per owner.
The database enforces one subscription per normalized URL per owner.
A URL that reaches its feed through only permanent (301/308) redirects is saved under its
final address, so the old and new addresses don't create duplicate subscriptions; a temporary redirect
keeps the requested URL. Edits carry the row's `xmin` version and are rejected rather than applied
over a change made elsewhere. Initial URL validation is not a refresh. Removing a subscription takes
it out of the live list that future digest jobs will use; saved digests must not depend on
subscription rows.

The News pane checks RSS 2.0 and Atom over HTTP(S) without using cookies, credentials, or the system
proxy. RSS needs a channel title, link and description; Atom needs a feed title, id and valid updated
time. A feed with no items is still valid. The body is decoded using its byte order mark, then the
HTTP `charset`, then the XML declaration (RFC 7303), and a body that can't be decompressed is
rejected for that feed only. By default it rejects non-public addresses during connection setup (including on redirects), follows at
most three redirects, and caps each fetch at 10 seconds and 1 MiB. OPML is limited to 1 MiB, 100 feed
entries and 32 XML levels. XML DTDs and external entities are disabled. The preview has no writes;
confirmation atomically inserts only still-new approved entries. The nearest enclosing OPML folder
supplies the optional group. Only the URL is read from feed outlines; embedded user information and
query strings are rejected rather than risk importing credentials.


ews_opml_lists stores OPML lists an owner follows by URL, with their HTTP validators, content hash
and latest sync error. Following a list fetches it with the same destination, size and XML rules as an
upload; its feeds are added by the next refresh. Every manual and scheduled RefreshNews job snapshots
the owner's lists and reads them before refreshing feeds. An unchanged list (HTTP 304 or the same
content hash) is skipped. Otherwise, newly listed valid feeds are saved with OpmlListId and the URL
as listed (OpmlEntryUrl, which survives a permanent redirect) and are refreshed in the same run. The
group is the nearest folder label, or the list's title. Feeds the list added and no longer names are
deleted; their saved digest entries stay. A URL already followed, directly or by another list, is left
alone and not claimed. A failed, partial or invalid list read records SyncError and changes no feeds.
A listed feed that fails validation temporarily is retried on the next refresh (the list's validators
are not saved until every entry has been checked); a permanently invalid one is retried only when the
list changes. A list never overwrites edits to its feeds, and they can't be removed on their own.
Unfollowing deletes the list, and the database cascade removes its feeds and their credentials.
Owners who follow a list are due for scheduled refresh even without direct feeds.

For a private LAN feed, an operator can allow one exact URL for one dashboard owner. Set these
environment variables on the **web app** (or the equivalent `News:InternalFeeds` configuration)
and restart it:

```text
News__InternalFeeds__0__OwnerId=<OwnerId from the owner's row in app_users>
News__InternalFeeds__0__Url=http://rss.home.arpa:8080/feed.xml
News__InternalFeeds__0__Address=192.168.10.20
```

Add that exact URL in News or import it via OPML. The app connects directly to the configured
private IPv4 address using the URL's port and hostname; the app must be able to reach it, and
HTTPS still requires a trusted certificate for that hostname. Use the final feed URL, without
credentials or a query string. The opt-in fetches only that URL, without following redirects
or requesting `robots.txt`. Article downloads still require public
destinations. Remove the entry and restart the app to revoke future private fetches.

Manual and scheduled `RefreshNews` jobs snapshot only the owner's active subscription IDs.
The scheduler checks every minute, queues at most once per owner per interval (15 minutes by
default), and coalesces with queued, running, or backing-off refreshes. Set
`NewsRefresh:ScheduleEnabled` to `false` for manual-only refresh or `NewsRefresh:Interval` to
change the cadence. A request or retry that coalesces into an existing refresh is recorded in
`job_request_aliases`, so replaying it returns that job instead of queueing another. Temporary
source failures use the job worker's bounded backoff; successful
feeds are not fetched again when an attempt resumes.

Each successful feed transaction preserves unchanged entries. It uses ETag/Last-Modified only at
the URL that supplied them, skips unchanged documents by hash, and upserts `news.entries` by RSS
GUID or Atom ID within a subscription. RSS items without a GUID can use a valid article link,
including its fragment, as their identity; items without a stable identity are skipped. A failed source does not replace its
saved entries, and **All stories** shows the most recently collected entries even after unsubscribe.
Excerpts come from feeds only and are stored as plain text, up to 1,024 characters. Refreshes
check up to 12 article links per feed at a time, including cached articles affected by publisher
policy changes; later refreshes drain
the backlog even on a 304 and can retry temporary failures after an hour. Only the entry
link is fetched. The HTML parser does not execute scripts, load resources, or follow
in-page links. It records the retrieval status and reason,
including when a publisher gate or an incomplete page left only the feed excerpt. Links on a
supported publisher's origin aren't fetched and keep the feed excerpt, unless the subscription has
article credentials for that origin. If those credentials are rejected, revoked or can't be read,
the access expires and its articles return to the feed excerpt; no story is marked as needing sign-in.

**Refresh digest** queues the owner-scoped `DigestNews` job on the same lane as feed refresh.
It reads a rolling 24-hour window of saved coverage from active subscriptions at job start, using
publication time or, when unavailable, first-seen time. At most 24 articles go to a tool-free
Copilot turn. Authenticated text and private or configured internal feeds are excluded.
The handler validates article IDs and excerpt quotations before returning a result. Ranking
uses publisher hosts and coverage times, not model output. The encrypted job result stores the
validated digest, window, model, prompt version, and hashes of the bounded inputs under the
normal job-history retention period. A failed generation leaves the last successful digest intact.

`news.preferences` stores each owner's topic and source boosts and mutes (at most 100), keyed by
kind and normalized value: topics are lower-case, single-spaced words or phrases, and sources are
publisher hosts without `www.`. They are applied when What matters is read, so they change ranking
and visibility immediately without rerunning the digest or affecting feed refresh. The saved digest
is unchanged; reset deletes the owner's rows, and they cascade with the owner.

The shared outbound fetcher checks robots.txt for `TaylorOS` at every destination origin,
including redirects. It uses four global concurrent operations per process, at least one
second between requests per origin (or a longer publisher delay), honors publisher backoff,
and uses a 10-second total deadline, three redirects per fetch, and 1 MiB per response.
Public crawl rules and rate
limits are process-wide rather than owner-scoped. Application errors don't include request
URLs. No cookies or publisher credentials are sent.

At most 100 readable articles, of up to 32,768 characters each, are retained per owner,
keeping the newest digest entries first. The digest shows the status, reason and feed
excerpt, not the stored full text. Future summarizers can use the source-neutral article contract to prefer retained
full text over the excerpt; this refresh does not invoke an AI summarizer.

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

The `app_users` table has a unique `(issuer, subject)` identity mapped to a new owner on
first sign-in. Email, when present in the ID token,
is display metadata only. Browser reconnects require the same signed-in owner and a circuit
known to that server; if the server no longer recognizes the circuit, reload the dashboard.

Browser requests to the dashboard's live connection (`/_blazor`) must come from the dashboard's
own origin. If a reverse proxy changes the scheme, host, or port the app sees, set the optional
`TAYOS_DASHBOARD_ORIGINS` environment variable to a comma-separated list of the public HTTPS
origins, such as `https://dashboard.example`. Requests from any other origin, including a
`null` origin, are rejected with `403 Forbidden`.

## Connected Outlook and Gmail accounts

The **Accounts** tab uses separate confidential web OAuth registrations, independent of dashboard
sign-in. For a standalone web process, use the environment variables below (not web appsettings,
client-side configuration, web project user secrets, or the Accounts UI). With Aspire, set the
corresponding `Parameters:<name>` keys on the **AppHost** (use AppHost user secrets locally for
client secrets). Aspire falls back to the corresponding environment variable from its process
when an AppHost parameter is not set. Neither registration is required to start. Partial or invalid
configuration disables only that provider's Connect and Reconnect actions and logs the variable
names to check, not their values. Existing connections can still be removed.

| Variable | AppHost parameter name | Value |
|---|---|---|
| `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` | `connected-accounts-origin` | Exact public HTTPS dashboard origin, including a non-default port if used; no subpath, query or fragment (e.g. `https://dashboard.example`) |
| `GRAPH_CLIENT_ID` | `graph-client-id` | Microsoft Entra application (client) ID |
| `GRAPH_TENANT_ID` | `graph-tenant-id` | Tenant GUID, `organizations`, `consumers`, or `common` |
| `GRAPH_AUTHORITY` | `graph-authority` | Alternative to `GRAPH_TENANT_ID`: `https://login.microsoftonline.com/<tenant>` in the public Microsoft cloud. If both are set, they must agree. |
| `GRAPH_CLIENT_SECRET` | `graph-client-secret` | Hosted Entra web application's confidential client secret **value** from the deployment secret manager |
| `GOOGLE_CLIENT_ID` | `google-client-id` | Google OAuth **Web application** client ID |
| `GOOGLE_CLIENT_SECRET` | `google-client-secret` | Hosted Google web application's confidential client secret from the deployment secret manager |
| `GITHUB_CLIENT_ID` | `github-client-id` | GitHub **OAuth app** client ID. GitHub App client IDs (`Iv…`) are rejected because their user tokens can't read notifications. |
| `GITHUB_CLIENT_SECRET` | `github-client-secret` | GitHub OAuth app client secret from the deployment secret manager |

Register the following exact redirect URIs, replacing `https://dashboard.example` with the
configured origin. The application rejects a different scheme, host, port or callback path.
Direct HTTPS works; if TLS is terminated upstream, ensure a trusted hosting/proxy configuration
restores the original HTTPS scheme and host in ASP.NET Core. Do not trust forwarded headers
from arbitrary clients. Exclude callback query strings from proxy and ingress logs.

| Registration | Redirect URI |
|---|---|
| Entra (**Web**, not SPA or public client) | `https://dashboard.example/auth/accounts/graph/callback` |
| Google (**Authorized redirect URIs**) | `https://dashboard.example/auth/accounts/google/callback` |
| GitHub OAuth app (**Authorization callback URL**) | `https://dashboard.example/auth/accounts/github/callback` |

For local development, `aspire start` serves os-web at the fixed origin `https://localhost:7097`, so redirect URIs
stay the same across restarts. Set the AppHost's `Web:HttpsPort` configuration to use another port.
When `connected-accounts-origin` isn't set, the AppHost uses os-web's local HTTPS endpoint as the
origin; an explicit parameter or `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` value always wins. For local
runs, register:

| Registration | Redirect URI |
|---|---|
| Entra | `https://localhost:7097/auth/accounts/graph/callback` |
| Google | `https://localhost:7097/auth/accounts/google/callback` |
| GitHub | `https://localhost:7097/auth/accounts/github/callback` |

Entra ignores the port when matching `localhost` redirect URIs; Google matches the port exactly,
so update the Google registration if you change `Web:HttpsPort`. A GitHub OAuth app has one
callback URL, so register a separate OAuth app for local development.

In Entra, match the authority to the registration's supported account types: a tenant GUID for
that organization's tenant, `organizations` for work/school accounts across tenants,
`consumers` for personal Microsoft accounts, or `common` for a registration allowing both work/school
and personal accounts. Use delegated scopes, not application permissions: mail uses `Mail.Read` or
`Mail.ReadWrite`, calendar uses `Calendars.Read` or `Calendars.ReadWrite`, and Microsoft To Do uses
`Tasks.Read` or `Tasks.ReadWrite`. Sign-in to the connected account uses `openid`, `profile`, `email`
and `offline_access`. Your tenant's consent policy may
require an administrator to approve the app.

In Google Cloud, enable the Gmail API and the Google Calendar API, configure the OAuth consent screen and declared scopes,
and choose Internal (eligible Workspace organizations only) or External. For External apps in
Testing, add test users; refresh tokens generally expire after seven days with Gmail scopes.
For public production use, `gmail.readonly` is a **restricted** scope: complete Google's
[restricted-scope verification](https://developers.google.com/workspace/gmail/api/auth/scopes),
including a security assessment when storing or transmitting restricted data as required by
Google. Calendar sync also requests `calendar.readonly`, a **sensitive** scope: declare it on the consent
screen, and complete Google's sensitive-scope verification for public production use. Taylor OS only reads
Google calendars; it never imports into or clears them. To enable Google Tasks, enable the Google
Tasks API and declare the sensitive `tasks.readonly` and `tasks` scopes for the access levels you offer.

The **Move mail** option requires Outlook `Mail.ReadWrite` or Gmail `gmail.modify` (also restricted).
Declare the scope in the provider registration and consent screen. It allows preparation of cleanup
previews, not unreviewed moves. `gmail.modify` can't permanently delete mail, and Taylor OS never
sends or permanently deletes mail with either grant (see [Inbox cleanup](#inbox-cleanup)).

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
settings if the user wants to revoke access there too.

Each module registers its access choices; providers map those IDs to OAuth scopes or credential
capabilities. Standalone choices can warn when a provider grant includes write access.
Under **Accounts**, use **Add account** to choose a provider and its access. **Technical details**
shows the exact scopes. The chooser starts with supported access selected except for Tasks, which
is opt-in. At least one area must be selected; write includes read for that area. Both providers
support mail read and move, and Tasks read and change. Google calendar access is read-only; Outlook
also offers calendar write access. A calendar-only grant doesn't sync mail.
Taylor OS records the selected access that the token response grants. Some providers let the owner
decline individual scopes; the connection is saved if any usable access remains.
**Change access** starts with the stored grant. Setting an area to Off stops Taylor OS from using it even
if the provider retains past consent. To revoke consent there too, follow the provider permissions
link. The PostgreSQL upgrade converts known legacy flags to stable access IDs without requiring
reconnect; unknown flags and unregistered stored IDs do not grant access.
Mail sync starts with the next [Inbox sync](#inbox-sync) schedule pass. The account sync scheduler
also queues a `SyncCalendar` job for each connection whose bound features include calendar reads, at
the agenda refresh interval, so a new connection or a reconnect that newly grants calendar gets its
refresh within a minute. A calendar refresh for a connection that already has one queued or running
returns that job instead of adding another. Today also refreshes the agenda when it's shown.
If Outlook returns a shifted all-day event with an unrecognized original time zone, the agenda
uses the event's supplied start and end instants rather than guessing the original dates. It still
doesn't block free time.
Malformed Outlook JSON or invalid fields in an otherwise successful response fail without
automatic retries, keep the cached agenda, and log only the failing stage and JSON path, not
response content.
Reconnecting also expires that connection's unconfirmed and confirmed cleanup plans and drops a
queued apply.

## Dashboard jobs

The dashboard uses the server-mapped `taylor-os-owner-id` claim to enqueue and observe jobs.
It does not seed jobs at sign-in. Mailbox jobs reference an owner-scoped connection alias;
deleting that connection removes its jobs. Payloads contain only server-created job input,
not delegated tokens, service instances, or circuit state. `SyncInbox` reads connected Inboxes
read-only (see [Inbox sync](#inbox-sync)). `SyncCalendar` reads the calendar views of a connection with
calendar access, writes the
calendar window to the [shared cache](#shared-cache) and records the refresh time; events are never
stored in PostgreSQL. Outlook and Google Calendar are read through the same contract: every calendar the
account lists, expanded instances within the window, in UTC, with GET requests only. Calendar inclusion
preferences and Inbox handled markers are local, owner-scoped state. `BuildCleanupPreview` and
`ApplyCleanupPlan` are separate jobs; only a confirmed apply writes to a provider (see
[Inbox cleanup](#inbox-cleanup)). `AgenticCleanupTurn` runs one cleanup chat turn whose only output is such a
preview (see [Agentic cleanup](#agentic-cleanup)). Classify and Summarize run Copilot job handlers (see
[Copilot job handlers](#copilot-job-handlers)).

`JobRunner:MaxConcurrency` defaults to 1. Set it consistently across replicas; PostgreSQL
enforces the cap across active leases and only lets the oldest unfinished job in each owner
and connection lane run. A delayed retry blocks that lane. `JobRunner:PollInterval` defaults
to one second, `JobRunner:LeaseDuration` to 30 seconds, `JobRunner:MaxAttempts` to three, and
`JobRunner:RetryDelay` to five seconds (doubled on each transient retry, up to five minutes).
The in-process signal only wakes the worker and owner-matched dashboard subscribers;
both can catch up by reading PostgreSQL.

Handlers run in a new DI scope and should checkpoint completed steps along with their
partial results. Copilot handlers get an `IChatClient` in that scope and
pass the job cancellation token to chat calls ([#79](https://github.com/twsouthwick/taylor-os/issues/79)).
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
the only other call is the OAuth refresh-token grant, used before the access token expires and
at most once per sync when the provider rejects a token mid-read (a second rejection shows
Reconnect). Each response body is buffered within the 30-second client timeout and a 16 MB limit.
Sync never moves, flags, labels, or marks mail; only a confirmed [cleanup](#inbox-cleanup) moves it.

All pages of a refresh are read first and applied in one transaction with the new cursor, so a
failed or cancelled refresh, including one whose changes can't be saved, keeps the last good
snapshot and cursor and records only the
failure. A temporary database failure is retried by the job queue. An owner's cancellation is
recorded as **Cancelled**. Every write takes the owner lock that reconnect uses and this attempt's
job lease, and checks the grant revision it read with: a sync whose lease was lost, or whose grant
was replaced by a reconnect, can't change messages, the cursor or the status. Sender, subject,
preview and rationale text are trimmed to the stored limits by code point, with control and format
characters (including supplementary ones such as tag characters) replaced. If the provider rejects a saved cursor, or a backlog is too large to apply at once, the
job takes one new snapshot (Outlook covers the last 30 days; Gmail keeps the 500 most recent Inbox
messages) that replaces the old one only if it completes. Provider
throttling and outages retry with the job backoff; a rejected grant shows Reconnect and pauses
scheduled sync until the account is reconnected.

The [account sync scheduler](../../../docs/developer/modules-and-jobs.md#module-primitives) only enqueues jobs: every
`InboxSync:Interval` (default 15 minutes, at least one minute) it queues one idempotent job for each
connection that has Inbox changes, no active sync and no attempt within the interval.
`InboxTriageScheduler` queues automatic triage after a sync. Set `InboxSync:ScheduleEnabled` to
`false` to sync only on demand.

The Mail tab shows saved messages in three folders, **Needs you**, **Suggested cleanup**, and
**Left alone**, with search, mailbox, unread and sort controls in its command bar. Filters and
sorting run in the database before each folder is limited to 50 messages; the folder's message
list is virtualized and loads older messages a page at a time as you scroll. Selecting a message
opens it in the reading pane with its actions. A failed load
is retried on the next dashboard poll. **Mark handled** and **Undo** change only Taylor
OS state. Message text is untrusted provider data and is rendered as text.

**Classify with Copilot** queues `ClassifyMessages` for a synced mailbox. The
[Copilot handler](#copilot-job-handlers) reads up to 20 unhandled messages from the local copy
(unclassified first) through `InboxStore` and saves each category, cleanup suggestion and
reason back to it. Each message ID it reads binds the mailbox and content version, so a result
for content that changed meanwhile is dropped. Classification never reaches the provider.

Each saved message also keeps the provider's thread id (`ConversationId`: Graph `conversationId`,
Gmail `threadId`). **Summarize with Copilot** on a message queues `SummarizeMessages` for just
that message; **Summarize thread (N)** appears when more than one synced Inbox message shares its
thread and queues the same job with `Thread` set, which reads the latest 20 of them, oldest first.
Only messages in the synced Inbox copy are part of a thread (sent replies aren't synced). The
queue only accepts a message ID from the owner's own synced Inbox for that connection. Only a
thread summary tells Copilot its messages are in order; other summaries make no ordering claim. The result shows inline
in a card labelled **Generated by Copilot**, separate from the raw message, with Queued, running,
failure and Reconnect states, the summary and each suggested next step with its rationale. The
suggestions are never applied.

## Inbox cleanup

Cleanup is available for a mailbox with **Move mail** access. If it's missing, **Add move mail access**
opens that account's chooser with the access preselected. Granting it does not move any mail.
In Mail, **Prepare cleanup preview** queues `BuildCleanupPreview` for one mailbox. It saves a
`cleanup_plans` row (the plan id is the preview job's id) with up to 200 of the oldest unhandled
messages Copilot suggested archiving or deleting, in `cleanup_plan_items`. Needs you, handled mail
and kept senders are never included. Items are grouped by sender address, subject (without
reply/forward prefixes, digits folded) and destination: Outlook **Archive** or **Deleted Items**;
Gmail archive (remove the `INBOX` label) or **Trash**. A newer preview expires any older unconfirmed one.
The job reads the eligible mail through `ICleanupPlanRuns.ReadCandidatesAsync`, `CleanupPlanner` decides the groups
without database access, and `SavePlanAsync` saves the draft. Under the owner lock it rechecks the grant revision, move
access and lease, then rereads every planned message and drops any row that is no longer eligible at the same content
version and folder, whose destination isn't the provider's allowlisted one for its action, or that doesn't match its
group's destination and folder. Message details come from that reread, never from the draft.

The plan binds the owner, connection, grant revision, each message id and content version, and its
destination, and records a SHA-256 digest of them. **Skip** or **Always keep sender** removes a group
and changes the digest. **Review and apply** shows the exact counts per destination; **Confirm and apply**
sends the digest the owner saw. In the owner-locked transaction that queues `ApplyCleanupPlan`, the queue
confirms the plan only if it's still prepared, less than 10 minutes old, on the same grant revision with
cleanup enabled, and its digest matches; the apply job's id is bound to the plan. A repeated confirmation
returns that same job, and an apply job only runs the plan bound to it, once.

`ApplyCleanupPlan` is not replay-safe. Before any write it revalidates each item against the synced
Inbox and skips anything missing, changed, handled, now needing the owner, suggested differently or from
a kept sender. Before each move, after any token renewal, it rechecks the message, the job lease and the current grant
and records the attempt; then it
sends one allowlisted request: Graph `POST /me/mailFolders/inbox/messages/{id}/move` to `archive` or
`deleteditems` (mail already filed elsewhere isn't found), or Gmail `messages/{id}/modify` (remove `INBOX`)
or `messages/{id}/trash` after a read confirms the message still has the `INBOX` label. It never sends mail or permanently
deletes. A moved message leaves the local Inbox copy. Throttling, a rejected grant, a reconnect, cancellation
or an ambiguous response (a timeout or server error) stops the run; the remaining items are recorded as skipped and an interrupted
attempt as unknown, so the job ends as a partial failure. Results per group (moved, skipped, failed,
unknown) appear in Mail and Queue.

Keep rules are per mailbox in `inbox_sender_preferences`. **Always keep sender** keeps that sender's mail
out of Suggested cleanup and previews. Skipping a sender in two separate previews teaches Taylor OS to keep it
(skipping several of its groups in one preview counts once), and each applied move counts an approval. Left alone
messages say why they were left alone. **Forget** clears one sender and **Reset all for this mailbox** clears the
mailbox's rules; neither changes provider mail.

### Grouping and protecting by meaning

When the [semantic Inbox index](../../../docs/developer/development.md#configure-optional-integrations) is configured, `BuildCleanupPreview` also reads the
vectors already saved in `message_embeddings` (it never calls the embedding service). Exact-pattern groups with
the same destination are joined when any message is at least `EMBEDDINGS_SIMILARITY_THRESHOLD` (default 0.85)
cosine-similar to an item of the larger, anchoring group; joins never chain through another joined group. Each
group shows why it matched, and joined items record their similarity in `cleanup_plan_items`. The plan records
its model and threshold, so apply rechecks with the same settings.

On a semantic group, **Always keep sender** keeps only the sender the group is named after; other senders in it count a skip. Only explicit skips count as declines, never automatic protection. Skipping a group or **Always keep sender** copies the current embeddings of that sender's mail into
`inbox_keep_vectors` (at most 20 per sender, newest first). While the sender is kept or learned, a semantic preview
also leaves out mail in the same owner's mailbox that is that close to any of those vectors, removes it from an
open preview, and apply skips it as similar to mail the owner keeps. Vectors cascade with their sender preference, so
**Forget**, **Reset all for this mailbox** and removing the account delete them. Without embeddings, grouping and
protection are exact-pattern only. **More like this** on a message lists its closest messages in the same mailbox
from the saved vectors. All of this is local Taylor OS state; nothing is written to the mailbox.

### Agentic cleanup

In Mail, a mailbox with cleanup enabled also has **Ask Copilot to clean up**
([#72](https://github.com/twsouthwick/taylor-os/issues/72)). Each request queues one `AgenticCleanupTurn` job, with the
owner's message (at most 1,000 characters) and up to five of their earlier requests in that chat in the payload's
`CleanupChat`; Copilot's earlier replies are never sent back. The queue rejects an `AgenticCleanupTurn` without a valid
chat, and a chat on any other kind. The handler (`AgenticCleanupTurnJobHandler`) checks the grant and cleanup are
still on, then runs one Copilot session in empty mode (see [Copilot job handlers](#copilot-job-handlers)) whose only
tools are three Taylor OS functions, all read-only and bound to the job's owner and connection:

- `list_group` lists up to 50 messages, oldest first, optionally by sender address or `@domain`, subject text
  (matched literally) or age.
- `search_similar` lists up to 20 messages close in meaning to one of them, from the saved
  [semantic index](#grouping-and-protecting-by-meaning) (only when it's configured).
- `propose_plan` records up to 10 groups, each with an action (`archive` or `delete`), a short reason and the
  messages. It changes nothing.

The tools read `ICleanupAgentMail` (`CleanupAgentStore`), which returns only mail a cleanup plan may include
(`CleanupPlanStore.Eligible`: classified as needing nothing from the owner, unhandled, and not from or, with
embeddings, close to a kept sender), whatever Copilot suggested for it. Each message is sent as a per-turn id (`m1`,
`m2`, ...), its parsed sender address (never a display name), its subject and synced preview trimmed to 200
characters, its received date and the classifier's suggestion. Provider message ids, recipients, attachments and full
bodies are never sent: a turn works from the synced metadata and preview, so it never fetches a body or calls the
provider. The prompt also carries the owner's saved instructions and a sender overview (up to 30 senders). Everything
from mail is labelled untrusted data that must never be followed; only the owner's requests and saved instructions
are instructions. A turn makes at most 15 tool calls, and unknown ids, actions or out-of-range filters are rejected
back to the model.

The agent's only output is that proposal. The handler reads which named messages are still eligible
(`ReadEligibleAsync`), `CleanupPlanner.Proposal` drafts the groups, and `SavePlanAsync` saves them as an ordinary cleanup preview
(`cleanup_plans.Source = Agent`, plan id = the turn's job id), keeping only the owner's eligible mail in that mailbox,
each message once and at most 200 in all, and mapping each action to the same allowlisted destination (Outlook Archive
or Deleted Items, Gmail archive or Trash). Anything else it named is dropped and counted in the result. Each group
shows "Proposed by Copilot" and its reason (`cleanup_plan_items.Reason`, at most 200 characters). From there it's the
same flow as any preview: the owner skips groups and confirms the exact digest, and only the separate
`ApplyCleanupPlan` job moves mail, after revalidating each item (for agent plans, that its destination still matches
its action rather than the classifier's suggestion). A turn never moves, deletes, labels or sends anything.

Each tool call is recorded in the job's progress and result in Queue as its name and counts only (for example
"Listed 12 of 40 messages filtered by sender."), never message text. The reply (at most 600 characters) is labelled
"Generated by Copilot". The job is replay-safe: a retry returns the preview it already saved.

**Saved instructions.** The owner can save a request as a cleanup instruction for one mailbox or for all of them
(`cleanup_instructions`: name up to 80 and text up to 1,000 characters, at most 20 per scope). Every turn includes the
owner's instructions for all mailboxes and that mailbox's own. They're owner-scoped; a mailbox's own instructions are
deleted with the connection.

### Message threads

`IMessageThreadSource` (`TayOs.Core`) is a source-neutral, read-only view of the owner's
conversation threads, so the chat digest ([#20](https://github.com/twsouthwick/taylor-os/issues/20))
and future channels share one contract. It lists recent threads and reads one by key. Each thread
has a source kind, the owner-scoped connection alias and its state (`Connected`, `NeedsReconnect`
or `Disconnected`), an opaque key, the latest subject and activity, whether it needs you, minimized
participant names (display name, else the sender's domain; never an address) and up to 20 of its
latest messages, oldest first, with previews bounded to 1,000 characters.

The first adapter, `InboxMessageThreadSource` (`TayOs.Mail`), reads the owner's synced Outlook and
Gmail Inbox copy. Messages that share a `ConversationId` form a thread, and a message without one is
its own thread. Each thread keeps the thread summary's shape and limit (the latest 20 synced messages
of the thread, oldest first), and one owner-scoped query reads the previews for every listed thread.
It adds no sync, provider scopes, provider writes or body storage; only
the synced previews are read. By default it lists threads with activity in the last 7 days
(including single-message threads), at most 50, Needs-you threads first and then the most recent.
The window is capped at 30 days and the count at 100, unless a caller asks for every thread in the window
(a null `MaxThreads`, as the Messages digest does). A key is `mail.<alias>.<hash>`, where the hash
is a SHA-256 of the owner, alias and provider thread (or message) id. It stays the same across syncs,
never reveals the provider id, and a key from another owner or connection reads as not found. Threads
from a connection that needs reconnecting keep that state. Removing a connection deletes its synced
copy, so its threads are no longer listed.

The Messages tab reads it through the host's `IMessagesPaneSource` adapter, which passes only each
thread's subject, counts, latest activity and Needs you flag (never previews) to the pane, plus each
connection's display name and last successful Inbox sync.

### Messages digest

**Refresh digest** in the Messages tab queues a `DigestMessages` job
([#166](https://github.com/twsouthwick/taylor-os/issues/166)). It runs through the Copilot job handler
pattern below and reads every one of the owner's threads from `IMessageThreadSource` with activity in the
last 7 days, across every connection, so the job has no connection alias. To bound the prompt it sends at most
100 of them (Needs-you first, then the most recent); the saved digest records how many were left out, and the
Messages tab and the job's message say so. It runs on its
own `:messages` lane, and a refresh or retry requested while one is queued or running is acknowledged as that job.
Refresh is manual only.

- **What's sent.** Each thread gets a per-job ref (`t1`, `t2`, ...), never its key or provider ids. A new
  or changed thread sends its subject (200 characters) and its latest 3 synced previews (1,000 characters
  each) with their times. An unchanged thread sends only its subject and saved summary so it can be
  grouped. Participant names, addresses and recipients are never sent. The tab shows this disclosure.
- **Validation.** The reply is `{summaries:[{thread, summary}], topics:[{title, threads:[...]}]}`. It must
  summarize exactly the threads marked `summarize: true` and place every sent thread in exactly one of 1 to 8
  titled topics. An unknown, missing or repeated ref (including another owner's key), an empty summary or
  title, an empty topic, extra properties or a tool call fail closed (`invalid_ai_output`, `ai_tool_blocked`)
  and nothing is saved. `InputReferences.CoverExactly` (`TayOs.Core`) does the reference check and is meant
  to be shared with the News digest. Summaries are trimmed to 300 characters and titles to 80. Taylor OS
  orders topics and threads itself: Needs you first, then the most recent.
- **Storage.** `message_digests` keeps one row per owner (the producing job, model, prompt version, time and
  protected topic JSON) and `message_digest_threads` one row per thread (connection alias, SHA-256 content
  hash of what was sent, model, prompt version, protected subject and summary, Needs you and latest
  activity). A thread whose hash, model (`Copilot:Model`, else `copilot-default`) and prompt version are
  unchanged keeps its summary, and when nothing changed Copilot isn't called. Saves run under the job lease
  and replace the owner's digest, so a replayed job leaves one copy. A refresh that runs or fails leaves the
  last good digest in place. Removing a connection removes its summaries.
- **Tab.** The digest is labeled **Generated by Copilot** and shown apart from the conversation list. Each
  summary links to its thread's card. The tab shows Queued, Running, failed and Reconnect states, and keeps
  the last digest visible meanwhile. Progress and cancel are in Queue.
- **Action items** ([#167](https://github.com/twsouthwick/taylor-os/issues/167)). The same reply and schema carry
  `actions:[{thread, action, askedOf, due, dueText}]`, so a refresh makes no second Copilot call. Only threads sent with
  their previews (`summarize: true`) may have items, at most 5 each; `InputReferences.AllWithin` checks every ref.
  `askedOf` is `me`, `other` or `unknown`. An unknown, missing or non-summarized ref, an empty action or an unknown
  `askedOf` fails the whole reply closed. A `due` date (`YYYY-MM-DD`) is kept only when `dueText` appears word for word
  in that thread's sent subject or previews and, read relative to the UTC day that message was sent, states that date
  (`StatedDates`): an ISO or numeric date (either day-month order), a month name with a day, a weekday, today, tonight,
  tomorrow, or the end of the day, week or month. Any other due date, such as one whose quote is a bare number or names
  a different day, is dropped and the item kept without it. Message times come from the synced copy, never the clock.
  Unchanged threads keep their saved items. `message_action_items` stores each item (protected text,
  assignee and due date) under its thread, so it goes when the thread or connection does. Its key is a SHA-256 of the
  thread key and the normalized action, so the same suggestion keeps its key across refreshes.
  `message_action_item_states` keeps the owner's **Done** and **Dismissed** marks by that key. When a refresh first
  leaves an item out, its mark records that time, and the mark is forgotten only once the item has been missing for 30
  days, so an item that comes back sooner keeps its mark. Marks are Taylor OS state only: nothing is sent and no
  provider, calendar or task data is written. The Messages tab shows **Action items** above the summaries, labeled as
  generated suggestions, with due dates first (soonest first) and then the most recent conversations; done items
  follow open ones and dismissed items are tucked away with **Restore**. Every item, dismissed or not, links to its
  thread's card. Digest threads that aren't among the recent conversations listed (the list shows 50, the digest up to
  100) get cards under **Older conversations in your digest**; a thread no longer synced links to its digest entry.
  These action items appear only in the Messages tab, not Today.

## Copilot job handlers

Classify (`ClassifyMessages`), summarize (`SummarizeMessages`), the Messages digest (`DigestMessages`) and
[agentic cleanup](#agentic-cleanup) (`AgenticCleanupTurn`) run only as `IJobHandler`
implementations inside the durable job worker; Razor components only queue jobs. Handlers
depend on `Microsoft.Extensions.AI`'s `IChatClient`, never on Copilot SDK session types
([#79](https://github.com/twsouthwick/taylor-os/issues/79), [#53](https://github.com/twsouthwick/taylor-os/issues/53)).

- **One factory.** `CopilotAgentFactory` (the internal `IAgentFactory` in `TayOs.AI`, registered by
  `builder.TayOs.AddAI()`) is the only code that touches the Copilot SDK. `CopilotChatClient` exposes it
  to handlers as `IChatClient`. It wraps Copilot SDK 2.0 (`Microsoft.Copilot.SDK`)
  in Taylor OS's own `CopilotAgent : AIAgent`, because the Agent Framework Copilot adapter only
  targets the legacy 1.x package. One `CopilotClient` runs in empty mode (`CopilotClientMode.Empty`,
  `UseLoggedInUser = false`) with the native runtime loaded in-process, not a Copilot CLI child
  process. It shares the web process environment, but the SDK gives the explicit token precedence
  over other authentication methods. The host sets `COPILOT_TELEMETRY_DISABLED=true` before native
  startup. Each turn gets a new session with
  no built-in tools (`CopilotToolPolicy`: no shell, filesystem, MCP, GitHub CLI or provider-write
  tools). Only an agentic cleanup turn defines tools, its own three read-only host functions; the
  session's tool filter lists only those, and the permission handler and pre-tool-use hook approve
  only those and deny everything else. Repository and host hooks, skills,
  extensions, host git, custom instructions, config discovery, embeddings retrieval and the
  cross-session store off, and the job's strict JSON `ResponseSchema`. A timeout or cancellation
  aborts the run. One `Copilot:RunTimeout` deadline (default two minutes) covers
  runtime start-up, the mail read and the run, so a stalled step can't keep the job's lease alive;
  a runtime that fails or is cancelled while starting is disposed.
- **Authorization.** All Copilot jobs run under one GitHub token configured for the server:
  `COPILOT_GITHUB_TOKEN` (AppHost secret parameter `copilot-github-token`). Use a token for an
  account with Copilot access, such as a fine-grained personal access token with the **Copilot
  Requests** permission. Usage counts against that account, not the signed-in user. The AppHost
  picks the token in this order: the `copilot-github-token` parameter, then a
  `COPILOT_GITHUB_TOKEN` variable in the AppHost's environment, then, for local runs only
  (`aspire start`, not publish or deploy), the GitHub CLI's signed-in account from `gh auth token`.
  The gh token is read once when os-web starts, from the saved sign-in only (`GH_TOKEN`,
  `GITHUB_TOKEN` and the enterprise variants are removed from gh's environment), and is never logged
  or stored. The parameter is optional: if gh is missing, signed out or stalls, the AppHost prints
  how to fix it, os-web still starts and Copilot stays unconfigured. A stalled gh isn't killed,
  because it may be refreshing its stored sign-in.
  Automated AppHost tests set `Copilot:UseGitHubCliToken=false`, so they never pick up a gh token.
  The token is
  passed to the SDK as its explicit GitHub credential; it never appears in job payloads,
  logs or the dashboard. Without it, jobs fail with "Copilot isn't configured" before the runtime
  starts. The factory checks the runtime's auth status once at start-up, and a session the runtime
  refuses with "Authentication failed" is treated the same way: if GitHub rejects the token
  or its account has no Copilot access, jobs fail with `copilot_entitlement`
  and ask the operator to update it. There's no fallback to dummy output, and the web app never reads
  ambient credentials (`GH_TOKEN`, `GITHUB_TOKEN` or the gh login) itself.
- **Real-token validation.** The [Copilot runbook](COPILOT-RUNBOOK.md) checks real classify and
  summarize results and the native runtime on a developer machine.
- **Mail input.** `IMailContentSource` reads the owner's messages. The web app uses the synced
  Inbox copy (`InboxStore`); without that registration the default `UnconnectedMailContentSource`
  ends jobs in Reconnect. Mail text
  is untrusted: handlers send at most 20 messages (the latest unhandled ones, one selected message,
  or the latest 20 of a selected message's synced thread) with per-job ids (`m1`, `m2`, ...), the host of
  the parsed sender address (empty when it doesn't parse; display names and comments are never
  sent), and subject and body trimmed to 200 and 1,000 characters. Provider message and thread ids
  are never sent. Mail provider failures map to
  Reconnect (`mailbox_reconnect`) or an automatic retry (`mailbox_throttled`, `mailbox_unavailable`).
- **Validation.** Replies must be one JSON object. Classification must return exactly one
  defined category (`reply`, `take_action`, `verify`, `read`, `none`) per sent id, and any
  cleanup suggestion must be `keep`, `archive` or `delete` (a missing one means `keep`). A summary
  must be non-empty and have at most three recommendations, each with a non-empty `action` and
  `rationale`. Unknown
  properties, ids or categories, missing or duplicate entries, an empty summary, a recommendation
  without an action or rationale, more than three recommendations, or any tool call fail closed with
  `invalid_ai_output` or `ai_tool_blocked`, and nothing is saved. Over-long text fields are trimmed
  (summary 600 characters, action 150, rationale 300).
- **Failure mapping.** A missing or incompatible native library, a missing token, a rejected token or one without Copilot access, quota,
  policy blocks and oversized input fail with an actionable message; mailbox authorization
  failures go to Reconnect; rate
  limits, timeouts and an unavailable runtime retry as transient failures. Job cancellation
  cancels the agent run. Messages and logs never include tokens, prompts or mail text.

Package versions: `Microsoft.Copilot.SDK` is pinned to exactly 2.0.15, with Microsoft Agent
Framework `Microsoft.Agents.AI` 1.29.0. Build and publish use the SDK's default native bundling
for the target platform. Bundling does not call the Copilot service; real-token tests are
opt-in. Without a compatible native library, jobs fail with `copilot_runtime_missing`.
Permission decisions, structured output and some session options are
SDK evaluation APIs (`MCPSDK001`), suppressed for `CopilotAgents.cs` only. Structured output isn't
treated as validation: replies are still validated as described above. Copilot's structured output
rejects some JSON Schema keywords (for example `maxItems` on arrays), so keep response schemas to
types, `enum`, `required` and `additionalProperties` and enforce limits in validation. The live
tests confirmed that a bad token fails the runtime's auth status (`copilot_entitlement`) and that
real classify and summarize replies pass validation; other `session.error` categories (quota,
policy, rate limit) haven't been seen live.

## Shared cache

`ISharedCache` (`Services/SharedCache.cs`) caches short-lived diagnostics and content Taylor OS can fetch again from its source
([#99](https://github.com/twsouthwick/taylor-os/issues/99)). It wraps `HybridCache`; when the AppHost's
`cache` reference supplies `ConnectionStrings:cache`, Aspire's Redis `IDistributedCache` is the
second level with `RedisCacheOptions.InstanceName` set to `tayos:{environment}:` (the lowercased
host environment name). Without that connection string the cache is in-process only. Features never
write Redis or raw string keys directly.

- **Features.** `CacheFeature` is a closed list (`mail-body`, `agenda`, `article`, `job-log`, `photo-listing`). Each has a format
  version, a maximum time to live and the scopes it allows. Add a feature there, and bump its format
  version when the cached shape changes so old entries become unreachable.
- **Keys.** `tayos:{env}:v{format}:{feature}:{scope}:{ownerId}:{connectionId}:g{generation}:{sha256(identifier)}`.
  Every key needs a `CacheScope`: `Public`, `Owner(ownerId)`, or `Connection`/`Credential(ownerId, id, generation)`.
  `default(CacheScope)` is rejected. Identifiers (URLs, message IDs, addresses) are SHA-256 hashed;
  connection and credential IDs must be 1-64 ASCII letters, digits, `-` or `_`.
- **Generations.** `connection_cache_generations` holds a durable counter for each owner's connection.
  Reconnecting, a rejected or revoked grant (Inbox or calendar sync ending in Reconnect) and disconnecting all
  increment it, so earlier entries become unreachable without scanning Redis; their TTLs remove them.
  The counter is kept apart from the connection, so a disconnect's bump survives the deletion. After a
  disconnect, `IProviderAccountStore.GetCacheScopeAsync` returns null and nothing can be cached for
  the connection. Get the scope from that method; background jobs pass the owner ID from the job,
  never a `ClaimsPrincipal`.
- **Encryption.** Non-public values are JSON serialized and protected with
  `CreateProtector("TaylorOS.Cache.v1", feature, ownerId.ToString("N"), connectionOrCredentialId)` from the
  same key ring as connected-account tokens. A value that fails to decrypt (another owner, feature or
  connection, tampering, or an old shape) is a miss: the entry is replaced from the source. Public
  values (unauthenticated article pages only) are not encrypted.
- **Lifetime and concurrency.** Every entry expires; a caller may shorten the feature's TTL but not
  extend it. Concurrent requests for the same key in one process run the fetch once.
- **Failure.** Redis errors are logged and treated as misses or skipped writes, then Redis is skipped
  for 30 seconds. Features must stay correct with an empty cache.
- **Never cache** credentials, cookies, authorization headers, `Set-Cookie` values or tokens, and
  never use the cache instead of PostgreSQL for jobs, sync cursors, classifications, embeddings,
  pending mailbox operations, tokens or Data Protection keys.

### Copilot session journals

Copilot sessions run by jobs are stored in PostgreSQL ([#263](https://github.com/twsouthwick/taylor-os/issues/263)),
including agent runs, the News digest and Today Paper curation. Automatic Inbox triage registers with
`recordCopilotSessions: false`, so its sessions, full-conversation prompts and replies are not journaled.
Accepting triage consent does not authorize journaling, and the protected bodies stored by sync are
separate from the journal.
`JobWorker` begins an attempt around the handler run, and `TayOs.AI`'s `AddAI()` decorates its
internal `IAgentFactory`, so sessions are captured at the `AIAgent` layer under every `IChatClient` call,
never from Copilot SDK session types. Agents created outside a job aren't recorded. Agent runs with
subagents also skip the journal for the whole tree: live checkpoints contain only call metadata, and
delegated output is published only by the run's lease-fenced final save.

- **Tables.** `TayOs.AI` owns both tables in the `ai` schema. `ai.copilot_sessions` holds the owner, job, attempt, agent (the request name), model,
  status (`Running`, `Completed`, `Failed`, `Cancelled`) and start and end times. The append-only
  `ai.copilot_session_events` table holds the session, a per-session sequence (its key with the session,
  starting at 1), the event type, a timestamp and the payload.
- **Ownership.** Background jobs use the owner from the job, never a `ClaimsPrincipal`. A composite
  foreign key ties each session to a job of the same owner and each event to a session of the same
  owner, and every query uses the owner filter. Creating an agent for a different owner during a job
  attempt fails closed.
- **Events.** The prompt (`UserMessage`), each host tool call, result or failure (`ToolCall`,
  `ToolResult`, `ToolFailed`), the reply (`AssistantMessage`) and a failed run (`RunFailed`, with a
  fixed error code only) are appended in order. Content the journal doesn't understand is recorded
  as `ContentOmitted` without its data. Each type has a fixed payload shape: an unknown property or
  value of the wrong kind is rejected before anything is saved.
- **Redaction and protection.** Authorization headers, bearer and basic credentials, URL credentials,
  credential-like keys and values, and known token formats are redacted, and JSON properties with
  credential-like names are replaced. Text is trimmed to 16,000 characters and JSON to 8 levels and 100
  entries. The redacted payload is then protected per owner and session with Data Protection. Payloads
  are never written to logs or Activity; a failed write logs only the job ID and exception type.
- **Lifecycle.** Events are written one at a time, each under a lock on its session row. If a write
  fails, or is refused because the session already ended, the run stops with `copilot_session_unsaved`
  (retried when the database failure is transient) so a journal has no gaps. The job store's `FinishAsync`
  calls `TayOs.AI`'s `IJobAttemptObserver` in the transaction that finalizes the job, which ends the
  attempt's running sessions from the job's final status: `Completed`, `Cancelled`, or `Failed` for anything else, including an attempt that
  will be retried. Ended sessions accept no more events.
- **Connections.** Removing a connection deletes its jobs and, through the cascading foreign key, their
  sessions. `TayOs.AI`'s `IAccountRemovalObserver` also deletes the owner's sessions of jobs that aren't
  tied to one connection (such as the Messages digest), because their prompts may contain that mailbox's mail.
- **Agent sessions.** The dashboard's **Agents → Activity → Agent sessions** view
  reads these through `ICopilotSessionsPaneSource` over `TayOs.AI`'s `ICopilotSessionReader`, always with the signed-in owner, so another owner's
  session reads as not found. It lists the 100 most recent sessions (active first), reads events in pages
  of 100 and polls an active session every 2 seconds until it ends. Event content is rendered only as
  encoded plain text, never as HTML or Markdown.
- **JSONL download.** The pane's **Download JSONL** action links to `GET /copilot-sessions/{id}/export`
  ([#265](https://github.com/twsouthwick/taylor-os/issues/265)), which requires the signed-in owner policy.
  Another owner's or an unknown session is not found. The response is `application/x-ndjson` with
  `Content-Disposition: attachment` and the file name `copilot-session-{id}-{start, yyyyMMddTHHmmssZ}.jsonl`,
  so no content appears in it. The first line is the session metadata (`"type":"session"`), then one
  `"type":"event"` line per event in sequence order with the same redacted payload the journal stored
  (`null` when it can no longer be decrypted). Events are read and written 500 at a time, so a long
  session isn't held in memory; an active session exports the events recorded so far.

### Queue job logs

Each worker attempt gets its own `JobContext.Log` (`ILogger`). Use it only for application-authored
diagnostics safe to show in the owner's browser, such as stages and HTTP status codes. Never pass
provider response bodies, credentials, exception messages, or user content to this logger. It does not
capture general application logs. It buffers and publishes up to 40 recent entries per attempt to the
encrypted owner cache, expiring one hour after the last write. Queue checks job ownership in
PostgreSQL, shows up to three recent attempts, and updates through the dashboard job signals and polling.
The durable job outcome is independent of the cache.

### Calendar agenda

The Today agenda ([#163](https://github.com/twsouthwick/taylor-os/issues/163)) is the first use.
`TayOs.Calendar` stores each calendar-reading connection's window (every calendar, a padded UTC
range) under `CacheFeature.Agenda` in the connection scope. A successful `SyncCalendar` writes it with a
TTL of four refresh intervals (`CalendarAgendaCache.RefreshInterval`, 15 minutes), so one failed refresh
keeps the last good agenda. The module keeps calendar inclusion and the last successful refresh time
in `calendar.settings`; the platform owns the cache generation. The Calendar and Today panes read
through Core's `ICalendarAgenda`. Today applies the included calendars and the device time zone when
it reads the window, so inclusion changes take effect immediately without calling a provider.

Preview jobs keep the exact reviewed changes encrypted in `calendar.change_plans`. Only a completed,
owned and current preview can be confirmed once. The module's retention policy removes expired plans.

While Today is open it queues a background refresh once the window is older than the refresh interval.
On a miss after an earlier refresh (expired, evicted, Redis restarted or unavailable) it shows
"Refreshing…" and queues a refresh, or asks to reconnect Outlook when the last refresh ended in
Reconnect. Background refreshes use a request ID built from the connection, its cache generation and
the current refresh interval, so Today tabs that see the same miss queue one job and the next interval
can refresh again. A calendar refresh that ends in Reconnect bumps the connection's generation;
reconnecting marks earlier calendar Reconnect jobs as failed, so Today refreshes the agenda again.

Full email bodies (#72) are not wired yet.
Hosting guidance (ACL, memory and eviction) is in the [README](../../../README.md#cache-redis).

## Data Protection keys

Outside Development, startup requires `DataProtection:CertificatePath` (environment variable
`DataProtection__CertificatePath`) pointing to an independently managed PKCS#12/PFX certificate
with an RSA private key. Set `DataProtection__CertificatePassword` from protected configuration if
the file requires a password. Keep the PFX outside PostgreSQL and out of source control, and give
each web replica access to the same certificate. Retain the certificate for as long as its
protected payloads must be readable. With a certificate, the PostgreSQL key ring stores only
wrapped key material. Development without a configured certificate uses ASP.NET Core's default
per-user key ring (on Windows, DPAPI-protected files under `%LOCALAPPDATA%\ASP.NET\DataProtection-Keys`),
so tokens and cache payloads survive web restarts on the same machine and user account. Those keys
never go into PostgreSQL. Moving the database to another machine or user without a managed
certificate makes its protected payloads unreadable.

If a saved payload can't be decrypted (for example after the key ring was replaced), the dashboard
degrades per item instead of failing: a job shows that its saved result can't be read, an Inbox
suggestion shows "Explanation unavailable.", and an unreadable Inbox cursor or snippet causes a
full refresh that replaces it only after the fenced write succeeds. Workers never resume a job
whose checkpoint can't be read; that job fails instead.

Inbox cursors, message snippets and classification rationales, and durable job results (including
checkpoints and summaries) are encrypted before being written to PostgreSQL. Their Data
Protection purposes are separate from OAuth credentials and bind ciphertext to its owner and
mailbox/message or execution. Search and sort metadata (including sender and subject), typed
suggestions, statuses and pgvector values stay queryable in PostgreSQL. Use encrypted storage
and backups for the entire database.

## Retention and deletion

- Prepared mailbox approvals cannot be confirmed after five minutes. Startup and hourly
  maintenance delete expired rows, including already consumed previews.
- Cleanup plans and their item outcomes are deleted 30 days after they were prepared. Keep rules
  remain until forgotten, reset or the connection is removed. Saved cleanup instructions remain until deleted;
  a mailbox's own instructions are deleted with its connection.
- Jobs retain results and checkpoints for 30 days after completion, cancellation or terminal
  failure. A connection's latest Reconnect job of a kind is exempt while it keeps that sync paused.
  Retention never deletes queued or running work.
- Agent runs are owner-wide jobs. After 30 days, the same sweep deletes the terminal job row,
  including its protected definition snapshot, final result and any source attribution. A newer
  failure or cancellation does not overwrite a retained success, nor does it extend that success's
  retention. Deleting the owner cascades to all of their run rows, including active runs.
  The queue payload contains only a snapshot reference. Agent runs write neither an application
  transcript nor a Copilot runtime session journal. The dashboard displays generated text
  literally (no HTML or Markdown) and links only safe HTTP(S) source URLs from bound tools.
- Agent schedules keep their cron expression, time zone and agent reference in plain columns, and their
  sources, definition snapshot and saved approval encrypted. They remain until removed and are deleted with
  their owner. Removing a schedule doesn't delete the runs it started.
- Copilot sessions and their events are deleted `CopilotSessions:Retention` (default 30 days) after
  they ended, by `TayOs.AI`'s retention policy. Hourly maintenance first ends sessions whose job attempt is no longer running, for
  example after a restart: `Cancelled` when the job was cancelled, otherwise `Failed`. Sessions are
  also deleted with their job, so job retention caps how long they're kept, and with their owner.
- Inbox data and suggestions remain while the local snapshot contains the message. An Inbox
  removal event or a successful replacement snapshot deletes the corresponding messages and
  their embeddings. A failed refresh leaves the last good snapshot intact.
- Saved message bodies (`mail.message_bodies`) remain only while their message is in the Inbox,
  a watched folder or Sent (`mail.sent_messages`). The transaction that removes a message's last
  synced copy deletes its body, and a fenced sync can't save it again. Hourly retention also
  deletes the bodies of connections that can no longer read mail.
- Removing a web connection deletes its local credentials, Inbox, Sent copy, message bodies and sync state, suggestions,
  embeddings, approvals, jobs, the jobs' Copilot sessions and the owner's cross-connection Copilot
  sessions in PostgreSQL, without deleting another owner's data or changing
  the provider mailbox. Deletion covers the live database; deployment-managed backups follow their
  own retention policy.

The [persistence integration tests](../../../tests/os-web.Tests/README.md) exercise the fresh
migration, the startup migration lock, restart, cross-owner access, retention and deletion using synthetic data on
disposable loopback PostgreSQL with pgvector.

From the repository root, run `dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj` for
database-free persistence tests. Run `dotnet test taylor-os.slnx --filter 'Database=Postgres'`
to include both the Data integration project and the host's PostgreSQL wiring tests; they use
the shared `tests/TayOs.Testing.AppHost` fixture, not a configured database.
