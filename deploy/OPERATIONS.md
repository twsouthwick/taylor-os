# Operating a hosted Taylor OS

This guide is for the person who runs a shared Taylor OS server. It covers which providers to
enable, the secrets they need and how to rotate them, onboarding people, retention, backup and
recovery, upgrades, monitoring and network access. Set-up of the Docker Compose stack itself is in
the [README](../README.md#set-up). Provider details link to the
[database and provider guide](../src/os-web/Data/README.md).

Taylor OS is configured only through environment variables (in this stack, `.env` and
[`compose.yaml`](compose.yaml)). App settings files, user secrets and the dashboard never hold
provider credentials. Hosted connections are separate grants that each person makes in
**Connections**.

## Provider matrix

Only PostgreSQL, the Data Protection certificate and sign-in are required. Every other provider is
off until all of its settings are present and valid. A partial or invalid provider logs the names
of the settings to fix (never their values) and disables only that provider. Blank values count as
unset.

| Provider | Settings | Enables | Without it |
|---|---|---|---|
| PostgreSQL with pgvector (required) | `ConnectionStrings__taylordb` | All saved data, jobs and the Data Protection key ring | The app doesn't start. |
| Data Protection certificate (required outside Development) | `DataProtection__CertificatePath`, `DataProtection__CertificatePassword` | Encrypts the key ring that protects tokens, cursors, snippets, job results and cache entries | The app doesn't start. |
| Sign-in (OIDC) | `TAYOS_OIDC_AUTHORITY`, `TAYOS_OIDC_ISSUER`, `TAYOS_OIDC_CLIENT_ID`, `TAYOS_OIDC_CLIENT_SECRET` | Signing in; every data surface is per signed-in owner | The app starts with sign-in and data surfaces disabled. |
| Redis cache | `ConnectionStrings__cache` | A shared second-level cache for content Taylor OS can fetch again | In-memory cache only. See [Cache (Redis)](../README.md#cache-redis). |
| Outlook (Microsoft Graph) | `GRAPH_CLIENT_ID`, `GRAPH_TENANT_ID` or `GRAPH_AUTHORITY`, `GRAPH_CLIENT_SECRET`, `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` | Connecting Outlook in **Connections**: selectable mail, calendar and Microsoft To Do read/write access | Outlook can't be connected; existing connections can still be removed. |
| Gmail, Google Calendar and Google Tasks | `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` | Connecting Gmail: selectable mail read/move, calendar read and tasks read/change access | Gmail can't be connected. |
| GitHub | `GITHUB_CLIENT_ID`, `GITHUB_CLIENT_SECRET`, `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` | Connecting a GitHub.com account: selectable activity, notifications, read-only tasks and opt-in private repository access. Each owner connects their own account; `COPILOT_GITHUB_TOKEN` is never used. Owners can instead connect **GitHub (personal access token)** with a classic token and no settings. Its `read:user` (or `user`), `notifications` and `repo` scopes must cover each selected area; `read:user` also covers tasks and `repo` also covers notifications. Fine-grained tokens are refused because they can't read notifications. The token's GitHub expiry drives the key countdown. | GitHub OAuth is listed as not configured; the personal access token kind is still available. |
| Copilot | `COPILOT_GITHUB_TOKEN` | Classify, summarize, the Messages digest and agentic cleanup, all under one server token | Those jobs fail with "Copilot isn't configured"; nothing falls back to sample output. |
| Embeddings | `EMBEDDINGS_ENDPOINT`, `EMBEDDINGS_MODEL`, `EMBEDDINGS_KEY`, optional `EMBEDDINGS_DIMENSIONS` and `EMBEDDINGS_SIMILARITY_THRESHOLD` | The semantic Inbox index, **More like this** and grouping cleanup by meaning | Cleanup groups by exact sender and subject only. See [optional integrations](../docs/developer/development.md#configure-optional-integrations). |
| Private News feeds | `News__InternalFeeds__<n>__OwnerId`, `__Url`, `__Address` | One exact LAN feed URL for one owner | News fetches only public addresses. See [News subscriptions](../src/os-web/Data/README.md#news-subscriptions). |
| Private credential accounts | `Accounts__PrivateNetwork__Enabled` and optional range settings | Owner-confirmed connections to LAN services | Credential accounts can connect only over public HTTPS. |
| Keyed providers | `Providers__<provider-id>__ApiKey` (AppHost parameter `<provider-id>-api-key`) | One shared API key for a provider that needs one, used for every owner | Connections lists the provider as not configured, and it makes no requests. |

For Traffic cameras, configure `idaho-511-api-key` and `udot-traffic-api-key` independently with keys
from the [Idaho 511](https://511.idaho.gov/developers/doc) and [UDOT Traffic](https://www.udottraffic.utah.gov/developers/doc)
developer portals. Set the corresponding `Providers__idaho-511__ApiKey` or `Providers__udot-traffic__ApiKey`
secret when deploying without the AppHost. Owners can then opt in to each configured source in Settings.
See the [Idaho 511 site policy](https://511.idaho.gov/about/privacy), which prohibits resale or
distribution of its information for profit, and the [UDOT Traffic disclaimer](https://www.udottraffic.utah.gov/about/disclaimer).

The Compose file passes the optional Outlook, Gmail, Copilot and embedding settings through from
`.env`, so enabling one is a matter of adding its values to `.env` and running
`docker compose up -d taylor-os`. `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` defaults to
`https://${TAYLOR_HOST}`. Check `docker compose logs taylor-os` afterwards for any
"connections are disabled" or "Embeddings disabled" warning.

When running with the Aspire AppHost instead, set the matching AppHost parameters (for example
`Parameters:graph-client-secret` or `Parameters:copilot-github-token`) or environment variables;
the AppHost forwards secrets as secret parameters. See
[Connected Outlook and Gmail accounts](../src/os-web/Data/README.md#connected-outlook-and-gmail-accounts)
and [Copilot job handlers](../src/os-web/Data/README.md#copilot-job-handlers).

## Private credential accounts

Set `Accounts__PrivateNetwork__Enabled=true` in the Taylor OS process environment and restart
the app. For Docker Compose, pass these settings to the `taylor-os` container's `environment`
(an `.env` entry by itself does not pass through). Leave this disabled unless owners should be
able to connect to services on the server's private network.

- With no explicit ranges, the feature allows the three RFC 1918 ranges. Set
  `Accounts__PrivateNetwork__AllowedRanges__0=192.168.10.15/32` (and additional numbered
  entries if needed) to **replace** those defaults with specific hosts or subnets. Prefer the
  smallest ranges you need, and keep administrative services off the allowed network.
- `Accounts__PrivateNetwork__AllowCarrierGradeNat=true` opts into `100.64.0.0/10`;
  `Accounts__PrivateNetwork__AllowIpv6UniqueLocal=true` opts into `fc00::/7`. When you supply
  explicit ranges, these flags only permit entries in those families; they do not add ranges.
  Loopback, link-local and known cloud metadata addresses remain disallowed.
- In **Connections**, the owner reviews the origin (`scheme://host:port`) and one resolved IP
  before Taylor OS contacts the service. Confirmations expire after five minutes. Mixed public
  and private DNS answers, or any answer outside the allowed private ranges for a private
  connection, are refused. Requests never follow redirects or resolve the hostname again;
  update the credentials and confirm again if the service's IP changes.
- Use HTTPS with a certificate trusted by the Taylor OS host or container and valid for the
  submitted name or IP. Taylor OS does not ignore certificate errors. Plain HTTP is permitted
  only for a confirmed, allowlisted private endpoint and shows an account warning because it
  sends credentials and data without encryption.

Removing a range or disabling the feature blocks existing connections to those addresses after
restart. This setting does not affect public outbound HTTP policy or `News:InternalFeeds`.

## OAuth redirect URLs and consent

| Registration | Redirect URI | Scopes and consent |
|---|---|---|
| Sign-in provider (confidential client, authorization code with PKCE) | `https://<taylor host>/signin-oidc` | `openid`, `email`, `profile`. Use a tenant-specific issuer. |
| Microsoft Entra **Web** application | `https://<taylor host>/auth/accounts/graph/callback` | Selectable delegated `Mail.Read`, `Mail.ReadWrite`, `Calendars.Read`, `Calendars.ReadWrite`, `Tasks.Read`, and `Tasks.ReadWrite`; always `openid`, `profile`, `email`, `offline_access`. Microsoft To Do is opt-in for both work/school and personal accounts. Your tenant may require admin consent. |
| Google **Web application** OAuth client | `https://<taylor host>/auth/accounts/google/callback` | Selectable `gmail.readonly` and `gmail.modify` (restricted), `calendar.readonly` (sensitive), and `tasks.readonly` and `tasks` (sensitive); always `openid`, `profile`, `email`. Enable the Gmail, Google Calendar and Google Tasks APIs. Public production use needs Google's restricted- and sensitive-scope verification. |
| GitHub **OAuth app** (not a GitHub App) | `https://<taylor host>/auth/accounts/github/callback` | Selectable `read:user` (GitHub activity and read-only tasks), `notifications` and `repo` (Private repositories, opt-in); always `offline_access` for expiring tokens with refresh tokens, and PKCE. GitHub has no read-only private scope, so `repo` grants read **and write** access; Taylor OS only reads. Organizations with OAuth app access restrictions hide their private resources until an owner approves the app. GitHub.com only. |

The callback origin must match `TAYOS_CONNECTED_ACCOUNTS_ORIGIN` exactly, including any
non-default port. Exclude callback query strings from proxy and access logs. The
[provider guide](../src/os-web/Data/README.md#connected-outlook-and-gmail-accounts) explains
partial consent and what changing access does.

## Secrets and rotation

Keep `.env` and `secrets/` private and out of source control. Each credential is used only by the
process that needs it, and none is written to job payloads, logs, the dashboard or the cache.

| Secret | Where it lives | How to rotate | Effect of rotating |
|---|---|---|---|
| Sign-in client secret | `TAYOS_OIDC_CLIENT_SECRET` in `.env`, its hash in `secrets/oidc_client_secret_digest` | Delete both, run `./init-secrets.sh`, then `docker compose up -d --force-recreate authelia taylor-os` | Restarting Taylor OS signs everyone out. |
| PostgreSQL password | `POSTGRES_PASSWORD` in `.env` | `docker compose exec postgres psql -U taylor -d taylordb -c "ALTER USER taylor PASSWORD '<new>'"`, update `.env`, then `docker compose up -d taylor-os` | Signs everyone out. Changing `.env` alone doesn't change an existing database's password. |
| Redis password | `REDIS_PASSWORD` in `.env`, its hash in `secrets/redis-users.acl` | Delete the `.env` line, run `./init-secrets.sh` (it rewrites the ACL), then `docker compose up -d --force-recreate redis taylor-os` | Empties the cache, which refills from the source. |
| Outlook, Gmail and GitHub client secrets | `GRAPH_CLIENT_SECRET`, `GOOGLE_CLIENT_SECRET`, `GITHUB_CLIENT_SECRET` in `.env` | Add a new secret in Entra, Google Cloud or the GitHub OAuth app, update `.env`, `docker compose up -d taylor-os`, then delete the old secret | Existing connections keep working; their saved grants belong to the same client ID. Changing the client ID itself means each owner removes and reconnects their accounts. |
| Copilot token | `COPILOT_GITHUB_TOKEN` in `.env` | Create a new token for an account with Copilot access, update `.env`, `docker compose up -d taylor-os`, then revoke the old token | Running Copilot jobs may fail and can be retried. An expired or revoked token fails jobs with `copilot_entitlement`. |
| Embeddings key | `EMBEDDINGS_KEY` in `.env` | Update `.env` and `docker compose up -d taylor-os` | None, unless the model or dimensions change, which regenerates vectors on the next sync. |
| Data Protection keys | Wrapped in PostgreSQL | Automatic: ASP.NET Core creates new keys every 90 days and keeps old ones for reading | None. |
| Image handle keys | `image_handle_keys`, protected with Data Protection | Automatic every 30 days; the previous key verifies for two more days. To force a rotation, delete the rows and restart every Taylor OS replica | Open dashboards reload their private images; nobody is signed out. |
| Data Protection certificate | `secrets/dataprotection.pfx` and `DATA_PROTECTION_CERTIFICATE_PASSWORD` | Not supported in place. Keep the certificate (generated for ten years) and back it up | Replacing it makes the key ring unreadable: everyone is signed out, every owner reconnects accounts, and protected payloads such as job results are lost. Supporting a second, older certificate for unwrapping is a follow-up. |
| Authelia session, storage and OIDC signing secrets | `secrets/` | Follow Authelia's guidance; the storage encryption key needs `authelia storage encryption change-key` | Depends on the secret; see Authelia's documentation. |

Revoke a leaked provider credential at the provider first, then rotate it here.

## Onboarding and offboarding

1. **Add a person** in the sign-in provider. In this stack, add them to
   `authelia/users_database.yml` and run `docker compose restart authelia`. With another provider,
   add them to the tenant the issuer represents.
2. On first sign-in, Taylor OS creates an empty owner for their issuer and subject. Email is only
   display text, so two people with the same email stay separate, and a changed email keeps the
   same data. Changing the issuer (for example `AUTH_HOST`) gives everyone a new, empty owner.
3. Each person connects their own mailboxes in **Connections** and selects the access they want to grant.
   Move mail access makes cleanup available; each cleanup still requires a confirmed preview.
   If Entra requires admin consent, an administrator approves the app
   once for the tenant. For a Google app in Testing, add each person as a test user. Connecting a
   mailbox does not enable inference; each owner can explicitly enable automatic triage for a
   selected mailbox in Today's **Inbox digest**.
4. **Remove a person** by disabling them in the sign-in provider and restarting Taylor OS, which
   revokes every session. This keeps their data. To delete mailbox data, they (or you, while they
   can still sign in) remove each connection in **Connections** first, which deletes its tokens, Inbox
   copy, suggestions, embeddings, plans and jobs without changing the mailbox. Account removal
   doesn't revoke the grant at the provider; revoke it in the provider's consent settings. Deleting
   a whole owner and the rest of their data (News, digests, job history) has no supported
   procedure yet.

### Hosted Inbox triage

Automatic triage uses the existing scheduled Inbox sync and durable worker. It needs a configured
Copilot token, mail access for the selected connection, and Inbox scheduling enabled. It requests
no additional OAuth scopes. Triage sends folder names and readable text from entire accessible
conversations to the configured Copilot service, in bounded chunks when needed. This includes
sent or archived messages in the same thread, with sender, subject and time. It does not send
attachments, load images, follow links in mail, or use model tools.

Taylor OS keeps protected summaries, categories, suggested actions, content fingerprints and owner
corrections. It does not journal triage's Copilot sessions or prompts. Sync stores protected
plain-text bodies separately for Inbox, Sent and watched folders, as described below. Triage consent
does not authorize journaling or control that separate sync storage.

When the disclosure changes, previously enabled mailboxes pause automatic triage until the owner
reviews it and enables triage again in Today's **Inbox digest**. Jobs under the previous consent stop
at their next authorization check; the last saved briefing remains available for the current grant.
A read, inference or coverage failure leaves the last good result visible with its freshness and the
problem. **Sync Inbox now** requests the next check; if the grant was rejected, reconnect in Accounts
and confirm triage again for the new grant. Disabling triage stops future processing and keeps the
last saved result for the current grant. Removing the connection removes it. Automatic triage never writes to the provider;
cleanup still requires an account-scoped preview and explicit Apply.

### Saved message text

Each Inbox sync also syncs the Sent folder and saves the full plain text of messages in the Inbox,
Sent and folders the owner chose to watch, for Gmail and Outlook, so the Messages pane can show a
conversation, including the owner's replies, without contacting the provider. It keeps the existing
sync windows, with no full-history backfill, and reads at most 50 missing bodies per sync, so a
large mailbox fills in over several syncs. It needs no additional OAuth scopes and never stores raw
MIME, attachments or remote content, or writes to the mailbox. Bodies are protected with the Data
Protection key ring in `mail.message_bodies`, one per owner, mailbox and message. Sync does not log
those bodies or send them to Copilot. A message in Sent alone is not a triage or cleanup target,
but triage can read it as part of a conversation that has a target in the Inbox or a watched folder.

The saved text mirrors synced mail; it isn't an archive. A body is deleted when its message leaves
the Inbox, Sent and every watched folder (including deletion, Spam and Trash), when its folder is
unwatched, and when the connection is removed. Retention also deletes, within the hour, the bodies
of a connection that lost mail access or was disconnected; until then they aren't shown.

### Hosted on-demand agent runs

`AgentRuns__AllowHostedInference` is off by default. Enabling it allows the run worker to use the host's
configured Copilot backend for explicitly started runs. Each run, schedule or digest reads only the
sources selected for it. A run can send
its configured instructions and bounded excerpts, timestamps and references from its selected tools to
hosted GitHub Copilot. Copilot handles that data under its service terms. Taylor OS journals the
run's Copilot session for its owner, redacted, trimmed and protected as described in
[Copilot session journals](../src/os-web/Data/README.md#copilot-session-journals). The encrypted configuration snapshot and bounded final result
follow normal job retention. Runs with subagents skip the session journal and disclose only status,
timings and counts in live progress. Set `AgentRuns__TreeRunTimeout` to change their overall deadline
(default `00:10:00`); nested turns still use `Copilot__RunTimeout`. Disabling the operator setting blocks new tool disclosures and final
results at the next authorization check; it cannot recall data already sent.

In **Agents → My agents → Built-in agents**, choose Daily Briefing and select at least one synced mailbox,
refreshed public feed, or included calendar. Confirm the disclosure for that run. The result marks
which sources had records, which were empty, and which weren't available to the run. Original record
links, when supplied by the source, are attached by Taylor OS rather than generated by Copilot.

In **Agents → Schedules**, owners can schedule a built-in or private agent with five-field cron
in an explicit time zone. Each web replica runs the schedule dispatcher; admission under the owner lock
queues each due tick at most once, so no singleton is needed. A schedule is off until the owner reviews
its upcoming times, confirms the disclosure and enables it. Turning `AgentRuns__AllowHostedInference`
off or losing source access pauses due schedules with an error the owner can act on.

The News digest starts from **News → Grouped digest** and appears in **Agents → Activity**. It uses
the same hosted-inference settings, but keeps its existing public News source policy and does not
enable a schedule.

### Provider setup

Server configuration makes a provider available; it doesn't make it run for anyone. In
**Connections**, a signed-in owner can add what a provider uses: an account, feed,
weather place or traffic camera. Services that require a separate opt-in have an **On/Off** switch
where they're used. GitHub Copilot and embeddings are under **AI and assistance**; NOAA radar and
alerts are under **Weather places**; DriveBC is under **Traffic cameras**.

Previously working sources keep working after an upgrade. Sources saved while their provider was
off stay listed, but do not run until the owner resumes the account, feed, list, place or camera.
Resume affects only that item. Optional NOAA radar and alerts are configured separately in
**Weather places**; saving a place does not add them. A saved NOAA choice carries over even if
forecasts for a place need to be resumed.
Searching for a place or camera and previewing a feed do not save a source or start recurring work.

### Design style

Each signed-in owner picks a design style in **Settings → Appearance**. It's saved in the
`dashboard_preferences` table and follows the owner across browsers. Existing owners start in
Taylor; the migration adds the table without backfilling rows. The color theme stays in each browser.

### Hosted Weather

Hosted forecasts and place search are off by default. **Weather places** remains available to
manage saved places and the separate NOAA choice. Set `Weather__AllowNonCommercialOpenMeteo=true` on the web host only
for an eligible non-commercial installation, such as a personal dashboard without subscriptions
or advertising. The free hosted API has no uptime guarantee and does not permit commercial use.
Taylor OS does not configure the commercial API in this release. See the [terms](https://open-meteo.com/en/terms),
[pricing](https://open-meteo.com/en/pricing), and [attribution requirements](https://open-meteo.com/en/licence).

Allow outbound HTTPS to `geocoding-api.open-meteo.com` and `api.open-meteo.com`. The free tier
limits use to below 600 calls/minute, 5,000/hour and 10,000/day, with a 300,000/month allowance.
The host caps the two APIs together at 250 requests per rolling hour per process. The provider
client doesn't retry requests or poll; the durable worker can retry a refresh job if all attempted
reads fail. Limits apply at the provider by application and egress IP: account
for other callers, process restarts and replicas before enabling the pane. Usage across
replicas or other apps on the same egress IP is not coordinated.

Open-Meteo receives the submitted city or postal code for search and the selected coordinates
for weather, not account identities or private place labels. No device location is requested.
Saved places, defaults and the °C/°F unit preference are stored in PostgreSQL for their owner, in the
`weather` schema; turning the pane off doesn't delete them. The pane credits Open-Meteo and GeoNames;
timestamped current conditions are model estimates, marked stale when at least one hour old.

One forecast response provides current conditions, the next 48 hours and a 7-day outlook, with
times in the place's own time zone. The forecast shows when it was retrieved and is marked stale
after one hour. Weather and Today's default-place summary reuse the latest in-process readings,
fetching missing data for the selected or default place when needed. **Refresh** in Weather
queues a job that reads forecast, alerts and radar for all of the owner's saved places. Today
asks the owner to choose a default rather than picking one.

Radar uses a separate NOAA/NWS provider, so allow outbound HTTPS to `mapservices.weather.noaa.gov`
as well (override it with `Weather__RadarUrl`). For a selected place, the host queries the
[MRMS base reflectivity image service](https://www.weather.gov/gis/cloudgiswebservices) with the
place's coordinates rounded to two decimal places, then downloads up to 10 recent frames and an NWS
reference map for a 400 km view. The app validates and caches the images in process; the browser
loads them from same-origin URLs that require sign-in and never contacts NOAA. A live read queries
the catalog and fetches uncached images. Places outside NOAA/NWS coverage (the United States and its
territories) show that radar isn't available. Radar failures don't affect current conditions or
the forecast.

Official alerts use the separate [NWS API](https://www.weather.gov/documentation/services-web-api),
so allow outbound HTTPS to `api.weather.gov` (override it with `Weather__AlertsUrl`). For a selected
place, the host requests active alerts for the place's coordinates rounded to two decimal places. Requests
carry a User-Agent that identifies the deployment, as NWS requires; set `Weather__AlertsUserAgent` to add
your own contact, and never include a user's identity. The pane shows each alert's severity, effective and
expiry times, area and a link to the issuing agency, and hides alerts once they expire. Places outside NWS
coverage (the United States and its territories) say that alerts aren't available. A failed alerts request
shows that alerts are temporarily unavailable and doesn't affect current conditions, the forecast or radar.
There are no push notifications.

Ski resorts inside the bundled NWS coverage use the same `Weather__AlertsUrl` and User-Agent for
`/points` and `/gridpoints` requests when the owner enables NOAA under **Settings → Weather places**.
Resorts outside that footprint
use Open-Meteo when configured and enabled; the Ski pane shows unavailable forecasts rather than
treating unknown snow as zero. See [ski resort links](../docs/developer/features-and-chains.md#ski-resort-links)
for the offline coverage source and cache lifetimes.

## Data retention

Retention runs at startup and hourly. Summary of the
[retention rules](../src/os-web/Data/README.md#retention-and-deletion):

- Prepared mailbox approvals expire after five minutes and cleanup previews after ten. Cleanup
  plans are deleted 30 days after they were prepared.
- Finished jobs keep their results for 30 days. Queued and running work is never deleted.
- Finished agent runs expire after 30 days, including their protected results and source
  attribution. Removing an owner also removes that owner's runs. A newer failure or cancellation
  doesn't change how long the last success is kept.
- The Inbox copy follows the mailbox: removed messages and their embeddings are deleted on the
  next successful sync. Saved Sent messages and message text follow the same rule, and message text
  of a connection that can no longer read mail is deleted hourly.
- Removing a connection deletes everything saved for it.
- Redis entries always expire (at most an hour for agendas and job logs, 15 minutes for mail
  bodies and six hours for public pages). Nothing in Redis needs backing up.

Backups follow your own retention. Deleting data from the live database doesn't remove it from
earlier backups.

## Backup and recovery

Back up `.env`, `secrets/`, `authelia/` and the database together; see [Back up](../README.md#back-up).
Encrypt the backups. The database dump contains encrypted tokens and payloads that the
certificate in `secrets/` can unwrap.

**Choose the image before restoring.** For a backup from the current migration baseline or later,
restore it with the image that was running when it was taken. After recovery, follow
[ordinary upgrades](#ordinary-upgrades) to move forward. A **pre-reset backup** is only for rollback
to the old image, with its matching configuration and secrets. Do not import that dump or copy any
of its rows into a new-baseline database. Simply switching the image tag does not roll back a
database.

For the stock Compose deployment, run these steps from `deploy/`:

1. If restoring in place, stop all Taylor OS replicas, Authelia and Redis before restoring their
   configuration and secrets. Restore `.env`, `secrets/` and `authelia/` from the same backup as
   the dump. Set `TAYLOR_OS_IMAGE` to the exact image tag or digest recorded with that backup.
2. Start only PostgreSQL: `docker compose up -d postgres`. Wait until it's ready.
3. If the PostgreSQL password changed since the backup and you're reusing the existing volume,
   set the database role password to the restored `POSTGRES_PASSWORD` before starting Taylor OS.
   The dump doesn't include role passwords, and `.env` can't change one on an existing volume.
   In the stock stack, open `docker compose exec postgres psql -U taylor -d postgres`, run
   `\password taylor` at the `psql` prompt, enter the restored password when prompted, then exit
   with `\q`. On managed PostgreSQL, use your database administrator's equivalent.
4. Verify the target database name and role, then replace only the Taylor OS database with the dump:

   ```bash
   docker compose exec -T postgres dropdb -U taylor --if-exists taylordb &&
   docker compose exec -T postgres createdb -U taylor taylordb &&
   docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U taylor -d taylordb < taylordb.sql
   ```

5. Only after the restore succeeds, start the stack with the pinned image: `docker compose up -d`.

If the Data Protection certificate is lost, a restored database can still be used, but everyone is
signed out, every owner must reconnect their accounts, and protected payloads are unreadable; the
dashboard shows those items as unavailable rather than failing. A failed or partial sync never
replaces the last good Inbox copy, so a transient outage needs no recovery.

## Upgrades and reviewed EF migrations

Before pulling or starting a new image, choose the path for your database:

- **Before the squashed `InitialCreate` baseline:** follow the [second one-time reset](#one-time-reset-for-pre-baseline-databases),
  even if you already performed the first reset. There is no in-place upgrade and no rows are retained.
- **On the new baseline or later:** follow [ordinary upgrades](#ordinary-upgrades); don't reset the database.
- **Fresh install:** follow [Set up](../README.md#set-up). Start with an empty database; no reset is needed.

If you're unsure which baseline an existing database uses, check its EF migration history for
the [squashed platform migration](../src/TayOs.Data.Postgres/Persistence/Migrations/20261230184439_InitialCreate.cs),
`20261230184439_InitialCreate`, before dropping anything.

At startup, before it serves requests or starts background work, Taylor OS applies EF Core
migrations under a PostgreSQL advisory lock and logs each one it applies. If a migration fails,
the app exits without running against the old schema. There are no automatic down-migrations.

### One-time reset for pre-baseline databases

This second reset ([#920](https://github.com/twsouthwick/taylor-os/issues/920)) replaces the baseline
from the [first reset (#469)](https://github.com/twsouthwick/taylor-os/issues/469). It discards all
Taylor OS rows, including saved data, connected accounts, jobs and the Data Protection key ring.

1. Stop all Taylor OS replicas (`docker compose stop taylor-os` in the stock stack). With
   PostgreSQL still running, take and verify an encrypted [backup](#backup-and-recovery). Keep it
   with the exact old image reference, matching configuration and secrets for rollback.
2. Drop and recreate **only** the Taylor OS database. For the stock Compose deployment, verify
   that `taylordb` and `taylor` are the target database and role before running:

   ```bash
   docker compose exec -T postgres dropdb -U taylor taylordb &&
   docker compose exec -T postgres createdb -U taylor taylordb
   ```

   For managed PostgreSQL, use your provider's equivalent and ensure the app role can create its
   schemas and install `vector` (or have the database administrator install `vector` first).
3. Leave the recreated database empty. [Start the new image](#start-the-new-image) to apply the
   new baseline, then sign in again, reconnect accounts and recreate settings. Do not import
   the pre-reset backup.

### Ordinary upgrades

After the reset, upgrade by applying new named migrations on top of the squashed baselines.
Stop all Taylor OS replicas, then take and verify an encrypted [backup](#backup-and-recovery) with
the exact previous image reference. Keep the existing database and [start the new image](#start-the-new-image).
If you need to roll back either upgrade path, use the [restore procedure](#backup-and-recovery)
with the previous image and its matching backup; don't start the old image against a newer schema.

### Start the new image

After completing the backup and, if required, the reset, pin the new `TAYLOR_OS_IMAGE` tag or
digest in `.env`. From `deploy/`, run `docker compose pull taylor-os && docker compose up -d taylor-os`
and watch the logs until startup finishes. Run one replica while migrations are applied.

After sign-in, **Settings** shows the full Git commit built into the running Taylor OS app.
Retagging the image doesn't change that value. Builds without a usable Git revision omit it.

### Reviewing EF migrations

The platform and each plugin start from separate `InitialCreate` migrations and histories.
Later builds append migrations to these new baselines. Taylor OS connects before migrating,
so the database must already exist. See [adding migrations](../docs/developer/data-and-persistence.md#adding-migrations).

For every change to the schema:

- Review the SQL as well as the C#. From the repository root:

  ```powershell
  dotnet tool restore
  dotnet ef migrations script --project src/TayOs.Data.Postgres --startup-project src/TayOs.Data.Postgres --context TayOsDbContext
  ```

  For a plugin, use `--startup-project src/os-web` and select its migrations context, for example
  `--context MailMigrationsDbContext`.

  Look for dropped or rewritten columns, table rewrites and long locks on large tables, and data
  moves that need the key ring. Protected payloads can only be written by the app, not in SQL
  (see [Data Protection keys](../src/os-web/Data/README.md#data-protection-keys)).
- CI fails if the platform or a registered plugin model disagrees with its snapshot
  and runs the PostgreSQL tests (fresh database, startup lock, restart) against pgvector. See
  [the test README](../tests/os-web.Tests/README.md#running-the-full-suite).
- Schema PRs merge one at a time.

## Monitoring

Taylor OS writes structured application logs to standard output (`docker compose logs taylor-os`).
The Compose stack still uses PostgreSQL's `pg_isready` before starting the web container. It does not
require an app-level probe, Aspire dashboard, or collector. For an external monitor, `GET /alive`
checks the web process and `GET /health` checks its PostgreSQL connection. The optional Redis cache
does not affect readiness. The endpoints return plain `Healthy` (200) or `Unhealthy` (503), with no
dependency details or credentials. Probes can use the same HTTPS hostname as the dashboard, or the
container's internal port with an allowed `Host` header.

An open dashboard first tries to reconnect to its existing Blazor circuit. During a web restart,
the visible tab stays on the recovery dialog and periodically checks `/health` after the initial
retries. Once the app is ready, if the old circuit cannot be recovered, the tab reloads its current
URL. A restart clears in-memory sign-in sessions, so users may need to sign in again. Unsaved
changes in the old circuit may be lost; saved data is not affected.

To opt in to OpenTelemetry, pass `OTEL_EXPORTER_OTLP_ENDPOINT` and any required OTLP protocol or
authentication settings to the `taylor-os` container environment (for example, via a Compose override).
Leave the endpoint unset to disable export. Only inbound request timing, method, route template and
status, plus .NET runtime metrics, are exported. Do not put secrets in telemetry resource attributes.

Application logs and the per-attempt job logs are designed to be safe to collect; saved job results are not:

- Application logs and per-attempt job logs never contain tokens, client secrets, authorization
  headers, cookies, prompts or message text (subjects, previews and bodies). Provider failures are
  logged by category and status code, and configuration problems by setting name.
- Saved job results (summaries, recommendations and cleanup groups) contain mail subjects, sender
  addresses and Copilot output. They are private owner data, encrypted at rest and shown only to their
  owner. Don't export the `jobs` tables or Queue pages to monitoring.
- ASP.NET Core's request diagnostics are limited to warnings because their raw query strings would
  include OAuth codes. Keep it that way, and keep callback query strings out of proxy logs.
- Queue shows each owner their own jobs, attempts and a short, application-authored log; use it
  to see failed, retried and Reconnect jobs.

Useful signals:

| Watch for | Meaning |
|---|---|
| The app exits at startup naming `DataProtection:CertificatePath` or a migration | Configuration or upgrade problem; nothing has been served. |
| "Sign-in is unavailable" or OIDC validation failures | Sign-in settings or the issuer changed. |
| "Outlook connections are disabled", "Gmail connections are disabled", "Embeddings disabled" | A partial or invalid optional provider. |
| Jobs failing with `copilot_entitlement` or "Copilot isn't configured" | Rotate or set `COPILOT_GITHUB_TOKEN`. |
| Many jobs ending in Reconnect | Grants revoked or expired at the provider, or a changed client registration. |
| Redis warnings followed by "skipping Redis" | The cache is unavailable; Taylor OS keeps working from the source. |

Don't raise log levels for `Microsoft.AspNetCore.Hosting.Diagnostics` or HTTP client logging in
production; both can record URLs with codes or tokens.

In Production, EF Core's SQL command category (`Microsoft.EntityFrameworkCore.Database.Command`)
logs only warnings and errors, so failed commands still appear but routine successful SQL doesn't.
Other application logs keep the `Information` default. To trace SQL temporarily, add this to the
`taylor-os` environment in a Compose override, then run `docker compose up -d taylor-os`:

```yaml
services:
  taylor-os:
    environment:
      Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command: Information
```

Command text is logged without parameter values. Leave sensitive-data logging off. When you're done,
remove the setting and run `docker compose up -d taylor-os` again to restore the default.

## Network access

Inbound, only the reverse proxy is reachable. In this stack Caddy publishes ports 80 and 443; the
app (port 8080), Authelia, PostgreSQL and Redis are on the internal Compose network with no
published ports. `ASPNETCORE_FORWARDEDHEADERS_ENABLED` trusts forwarded headers from any source,
which is safe only while the app port stays unpublished. Redis allows only the `tayos` ACL user.

Outbound, allow only what the enabled providers need:

| Provider | Destinations |
|---|---|
| Sign-in | The OIDC authority (in this stack, Authelia through Caddy's internal alias) |
| Outlook | `login.microsoftonline.com`, `graph.microsoft.com` |
| Gmail, Google Calendar and Google Tasks | `accounts.google.com`, `oauth2.googleapis.com`, `openidconnect.googleapis.com`, `gmail.googleapis.com`, `tasks.googleapis.com`, `www.googleapis.com` |
| Copilot | GitHub and the GitHub Copilot service, as required for the token's account |
| Embeddings | The host in `EMBEDDINGS_ENDPOINT` |
| News | Any public HTTP(S) site the owners subscribe to, plus configured private feed addresses |
| WSDOT traffic cameras | `apps.wsdot.wa.gov`, for the public camera list, at most once a day; `images.wsdot.wa.gov`, for snapshots of saved cameras while the Traffic pane is open, each reused for up to a minute |
| Idaho 511 and UDOT Traffic cameras | `511.idaho.gov` and `www.udottraffic.utah.gov`, respectively, for keyed catalogs (at most one attempt per source per day) and public snapshots of saved cameras, each reused for up to a minute |
| WSDOT mountain passes | `wsdot.wa.gov`, for the keyless RSS report and KML locations, at most once per ten minutes across owners; fetched only after an owner enables Mountain pass conditions and opens the Ski pane |
| Avalanche.org | `api.avalanche.org`, for the public zone catalog shared across opted-in owners and refreshed at most once every 30 minutes. Forecast links are opened by the browser, not fetched by the server. |
| Avalanche Canada | `api.avalanche.ca`, for public forecast metadata, areas, and product validity. No API key is used. The zone catalog is shared across opted-in owners and refreshed at most once every 30 minutes. Full forecast links are opened in the browser. |
| ODOT TripCheck traffic cameras | `api.odot.state.or.us`, for the camera inventory, at most once every 24 hours; `tripcheck.com` and `www.tripcheck.com`, for snapshots of saved cameras. Both go through shared server-side caches. The host reads the subscription key from the secret setting `Providers__tripcheck__ApiKey` and sends it only with the inventory request. |
| Mail cleanup unsubscribe | DNS TXT lookups through the host's resolver for senders' DKIM keys when a cleanup review is prepared, and one HTTPS POST (port 443) to a public sender address for each unsubscribe an owner approves |

News deliberately reaches arbitrary public sites; it refuses private and loopback addresses unless
an exact feed is allowed per owner. If you can't allow general web egress, leave News unused.
Approved unsubscribes likewise go to arbitrary public HTTPS hosts and refuse private and loopback
addresses; without that egress the request is reported as unknown or failed and the cleanup still
applies.
PostgreSQL and Redis need no outbound access.

Adaptive Card images are fetched by the app, only from approved sources, and the browser loads them
from the app's owner-authorized `/cards/images/{key}` endpoint rather than from the source. None are
approved by default, so cards show alt text instead. To allow images, list hosts in
`Cards__Images__AllowedHosts__0`, `Cards__Images__AllowedHosts__1`, … (`images.example.com` or
`*.example.com`). Optionally set `Cards__Images__ProxyUrl` to an `https` image proxy that takes the
source as its `url` query parameter; the app then fetches allowed sources through it. The proxy no
longer makes unlisted hosts eligible, so a deployment that relied on `ProxyUrl` alone must now list its
image hosts. The app fails to start if either setting is invalid. The app needs outbound HTTPS to the
allowed hosts, or to the proxy, which may be on a private network; allowed hosts fetched directly must
resolve to public addresses. Images are kept per owner in a bounded process-local memory cache for at
most an hour, never longer than the source allows, and not in PostgreSQL.

## Rollout gates

Before enabling a provider for more people:

1. The automated checks pass on the deployed revision: `dotnet test taylor-os.slnx` with the
   PostgreSQL and Aspire integration tests. They cover two-owner isolation with synthetic data:
   - [`TwoUserSmokeTests`](../tests/os-web.Tests/TwoUserSmokeTests.cs): two owners with colliding
     message ids run Copilot classification (a scripted fake agent with typed, validated output),
     a cleanup preview and a confirmed apply through the real job worker. Only the confirming
     owner's previewed messages move, with that owner's grant; a guessed job id, another owner's
     confirmation or a changed digest moves nothing; and a repeated confirmation never moves twice.
   - [`AutheliaSignInTests`](../tests/os-web.Tests/AutheliaSignInTests.cs): real OIDC sign-in,
     same-email owners, wrong issuer and audience, and guessed Blazor circuit ids.
   - [`OwnerSignInTests`](../tests/os-web.Tests/OwnerSignInTests.cs), `ConnectedAccountFlowTests`
     and `CleanupScenarioTests`: guessed mailbox operation and job ids, reconnect, preview expiry
     and revalidation at apply.
2. An operator verifies the parts that need real accounts, on a test tenant and mailbox:
   - Sign in as two test users and confirm each sees only their own Accounts, Mail and Queue.
   - Connect a test Outlook and Gmail account through real consent, refresh, and close the browser
     while a sync runs; it should finish and show on the next visit.
   - Prepare a cleanup preview, confirm it, and check that only the previewed messages moved to
     Archive, Deleted Items or Trash.
   - Run the [Copilot runbook](../src/os-web/Data/COPILOT-RUNBOOK.md) with a real token on the
     hosted image's platform (linux-x64 for the published container).
