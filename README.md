# Taylor OS

Taylor OS is a personal dashboard for your schedule, tasks, mail, news, weather, and the work you
hand off to agents. Each person signs in with their own account and sees only their own data.

Choose where to run Taylor OS:

| Environment | Start here |
|---|---|
| Local development | [Developer quick start](DEVELOPER.md#developer-quick-start). The Aspire AppHost starts the dashboard, a development sign-in provider and its dependencies. You can open the dashboard without connecting a mailbox or enabling Copilot. |
| Hosted on your own server | [Docker Compose setup](#set-up). The checked-in stack runs the web image with [Authelia](https://www.authelia.com/) for sign-in and [Caddy](https://caddyserver.com/) for HTTPS. |
| Hosted on an existing container platform | [Operations guide](deploy/OPERATIONS.md). Bring your own HTTPS ingress, OIDC provider and database; the local Aspire stack is not a production deployment recipe. |

> [!NOTE]
> Taylor OS is early. Connected accounts, Copilot, and Weather are optional and off until configured.
> Inbox and calendar sync are read-only. Copilot features need a server token. Mailbox cleanup
> requires a separate reviewed confirmation; task edits require explicit write access. See
> [OPERATIONS.md](deploy/OPERATIONS.md) for what to enable and how to run a shared server.

Open **Today** for your current or next meeting, next free block, today's agenda, and the Inbox
messages that need you. **Handled**, **Not for me**, and **Undo** change only Taylor OS state. Open a
message directly in Mail, or view the full Needs you folder there. Now / Next shows today's agenda in
your device's time zone, with overlaps and free time from selected calendars during weekday working
hours (9 AM–5 PM). Choose **Open Calendar** to look ahead. Today doesn't book or change events.

Today also flags saved ski resorts with notable snowfall in the next 24 hours, a measured rise in
snow depth, considerable or higher avalanche danger, or nearby pass restrictions. Each highlight
opens **Ski** for the details. Only available reports from enabled sources contribute.

Choose **Refresh** in Today's command bar to refresh every connected calendar and Inbox at once. It's
highlighted when a source is stale or its last refresh failed, and shows progress while refreshes run.
The freshness chip next to it opens Sources without hiding Today. Refresh each connected calendar or
Inbox and see its last successful sync. Choose which calendars to use in **Connections** or in
Calendar's **Calendars** drawer. Unselected calendars don't appear in Calendar, Today or agent runs.
Today refreshes calendars in the background every 15 minutes and keeps the last good agenda while
it is cached for up to an hour.
When jobs are active, the **Running** pill opens **Queue**.

Manage optional services in **Connections**: Copilot and embeddings are under
**AI and assistance**, radar and alerts are under **Weather places**, and camera sources are under
**Traffic cameras**. Turning on a service doesn't connect an account or grant account access.

In Today's **Inbox digest**, choose a mailbox and open **Set up automatic triage** to review what
Copilot sees before enabling it. Taylor OS backfills the current Inbox, then checks conversations
after Inbox syncs. Today updates without a refresh; **Read briefing** opens the saved categories,
conversation summaries and next steps. Turning triage off keeps the last saved briefing. If you haven't opted in, **Refresh
briefing** still builds a manual briefing from synced previews.

Mail opens on **Inbox**, a plain list of every synced Inbox message, newest first, with its own
reading pane. Taylor OS's triage folders (**Needs you**, **Suggested cleanup**, **Left alone**),
**Briefing**, **Cleanup** and the Copilot summary and sender actions are on the **Analysis** tab
(`/mail/analysis`). Links from Today's Needs you and Inbox digest open Analysis.

Choose **Review cleanup** to open **Mail → Analysis → Briefing**. Cleanup uses Mail's saved classifications,
so classify the Inbox first to see cleanup suggestions. Open a line for details and **Show email** for
its synced preview. Action checkboxes and corrections never change your mailbox. Use **Needs me** to
put an item in Needs you; classifying unchanged mail won't override that choice. **Apply all** prepares
one review of the selected account's archive and delete changes, with Needs you protected. Nothing moves
until you confirm that review. For deleted junk whose sender signed a one-click unsubscribe request
(verified by its DKIM signature when the review is prepared), the review also offers **Also unsubscribe**.
It's off until you choose it, sends one HTTPS request to the signed address and never sends email or
opens a link. Activity reports the outcome with the signing domain only, never the unsubscribe address.

Open **Calendar** for a read-only week or day view of your selected Outlook, Google and subscribed calendars.
Open an event to see its details. The **Calendars** drawer shows sync freshness and lets you
refresh your calendars or change which ones Taylor OS uses. The Calendar pane doesn't offer
import or clear actions.

To subscribe to a calendar feed, go to **Connections → Connect an account → ICS calendar** and
paste its `https://` or `webcal://` link. The calendar's published name is used unless you enter a
display name. You can change it under **Update credentials**. Taylor OS hides the saved link and
keeps the last cached agenda if a refresh fails. Accounts shows a warning until a later refresh
succeeds. Events published without a time zone use your device's zone in Calendar and Today.
Scheduled agents use their schedule's zone; agents without a known zone report those events as local times.

To see iCloud, Fastmail, Nextcloud or other CalDAV calendars, go to **Connections → Connect an account →
CalDAV calendar** and enter the server address, your username and an app-specific password (iCloud and
Fastmail require one). Choose calendar access, task access, or both. If the server rejects the password,
Accounts asks you to update it. Taylor OS keeps credentials on the configured server origin, so a server
that advertises a calendar home on another host can't be connected yet. This can affect iCloud discovery
for both calendars and to-do lists.

Nextcloud Tasks and some older iCloud Reminders lists are exposed as CalDAV to-do lists. Newer iCloud
Reminders and calendar-only servers may not expose any. After refreshing the account in **Tasks**, a
successful discovery with no lists displays **No task lists found**, not an account error. CalDAV tasks
are read-only and due items can appear on Today. Taylor OS reads the recurring tasks and exceptions the
server returns; it doesn't generate future tasks from recurrence rules. Timed due dates without a time
zone use the calendar's default zone when supplied, and otherwise UTC.

To connect Home Assistant, sign in to Home Assistant as a dedicated non-admin user. Open your
profile's **Security** tab, find **Long-lived access tokens**, select **Create token**, and copy
the token. In Taylor OS, go to **Connections → Connect an account → Home Assistant**, enter the
server's base URL and the token, and select the read access you want to grant. Nothing is selected
for you. Each household member connects separately. With calendar read access, the Home Assistant
calendars you choose in Accounts appear in Calendar and Today as a read-only source. A server without
calendars shows none found. With task read access, its to-do lists appear in Tasks and Today as a
read-only source; complete or edit items in Home Assistant. Taylor OS finds to-do lists in Home
Assistant's entity registry, so YAML to-do lists without a `unique_id` don't appear. While any to-do
list is offline, or the registry lists one that no longer exists, Tasks keeps the last refreshed lists;
remove or disable to-do entities that no longer exist in Home Assistant. When a list Tasks already
shows no longer exists, the failed refresh in **Queue** names it.

With **Read home status** granted, open **Home devices** to search your server by name or entity ID
and choose up to 50 devices per account. Search results aren't saved. People, device trackers,
zones, presence and occupancy sensors, and cameras ask for a second confirmation: Home shows a
person or presence sensor only as Home, Away or Unavailable, and a camera only as its state, never
an image. **Home** groups devices by their Home Assistant area. Give a device a room to override
its area; devices with neither appear under **Other**. Home refreshes your chosen devices every five
minutes, or when you select **Refresh**, and keeps only each device's latest reading. It checks
areas at most once an hour, and on every **Refresh**. If it can't read the areas, it keeps the last
ones it found and tries again an hour later. It shows readings older than 15 minutes as stale, keeps
the last readings when the server can't be reached, and asks you to update the token if Home
Assistant rejects it. Home only reads: it can't control devices. You can select a Home account as
an agent source to read live states for up to ten of its chosen devices at a time. Ask about a
specific device or area if the list is incomplete. Sensitive devices are never sent to the model,
and Home status isn't added automatically to Daily Briefing or Today.

Use public HTTPS, or an operator-allowed LAN address (for example `http://homeassistant.local:8123`)
with [private credential accounts](deploy/OPERATIONS.md#private-credential-accounts) enabled. Review
and confirm the LAN address when asked; prefer HTTPS so the token isn't sent in clear text. If the
server is temporarily unavailable, try again after it comes back. To rotate a token, create a new
one in Home Assistant, select **Update credentials** in Taylor OS, and revoke the old token in Home
Assistant. In Accounts, select **Check connection** to verify a saved token without changing it.
If Home Assistant rejects it, Taylor OS marks the connection for a credential update.

To connect Immich, sign in to Immich and open **Account Settings → API Keys**. Create a key with only
these permissions: `user.read`, `memory.read`, `album.read`, `asset.read` and `asset.view`. Taylor OS
refuses keys with any other permission, including `all`, admin, write, share and download permissions.
In Taylor OS, go to **Connections → Connect an account → Immich**, enter the server's base URL and
the key, and select **Read photos**. Taylor OS supports Immich 4.x. Each household member connects
separately.

With **Read photos** granted, Today shows an **On this day** card with up to four thumbnails for
each earlier year from Immich's own "On this day" memories. Selecting a thumbnail opens the photo in
Immich. Memories are read once a day per account, in your display time zone. If Immich can't be
reached, Taylor OS tries again six hours later the same day; if Immich asks it to slow down, it waits
until the next day. Reconnecting the account allows a fresh read right away. Birthday memories,
and locked, hidden and trashed photos, are skipped, and no people or location details are read or
shown. Thumbnails load through Taylor OS's private image links, never directly from Immich. A server
on plain HTTP (such as a LAN address) still shows thumbnails, but they don't link to Immich, because
Taylor OS only opens HTTPS links. The card is hidden when there are no memories for today.

The **Photos** pane lists your Immich albums and shows a scrolling grid of thumbnails for your recent
photos or one album, newest first. Selecting a thumbnail opens a larger preview with an **Open in
Immich** link; videos show only as thumbnails and play in Immich. The grid reads 60 photos at a time
as you scroll, up to the newest 3,000 photos of a collection and 500 albums. Album names, counts and
photo lists are kept for at most five minutes, encrypted and tied to the connection, and are never
saved to the database; **Refresh** reads them again. Locked, hidden and trashed photos are skipped,
and there are no people, map or location views. On a plain-HTTP server, previews show but don't link
to Immich.

When you select a Photos account as an agent source, the model can read up to ten album or
already-synced memory summaries at a time. It receives only short titles, dates when available,
and counts, never images or links. Memory counts describe the saved sample, not the full library.
Photos aren't added automatically to Daily Briefing.

Use public HTTPS, or an operator-allowed LAN address (for example `http://immich.local:2283`) with
[private credential accounts](deploy/OPERATIONS.md#private-credential-accounts) enabled. Review and
confirm the LAN address when asked; prefer HTTPS so the key isn't sent in clear text. If Immich
rejects the key, create a new one with the same permissions and select **Update credentials**.

Connect your own Jellyfin user in **Connections → Connect an account → Jellyfin** with your server's
base URL, username and password, then choose **Read media**. For a LAN-only server, the Taylor OS
operator must [allow private credential connections](deploy/OPERATIONS.md#private-credential-accounts),
and you'll confirm the destination before Taylor OS sends your password. Taylor OS saves the user
token, not the password. Jellyfin tokens are unscoped, so a non-administrator account is recommended;
connecting an administrator requires a separate confirmation. Use **Check connection** to verify
the saved token and **Update credentials** to sign in again if it was rejected.

With Jellyfin connected, the **Media** pane shows what you're part-way through and the titles
recently added to each video library, and a Today card shows a few continue-watching titles with
their progress. Select a title to open it in Jellyfin. Taylor OS reads these lists when you open
the pane or select **Refresh**, and doesn't save them, play anything or proxy video. Taylor OS
uses the Jellyfin 10.9 or later API.

Taylor OS starts with **Sage** (warm white and soft green). Use the theme picker in Settings to
choose **System** (follows your device), **Paper** (light blue and white), **Midnight** (dark navy), or
**Violet** (warm cream and taupe with dusty mauve accents).
Taylor OS remembers the theme in your browser.

The **Design** picker next to it changes the dashboard's shapes, type and controls. **Taylor** is the
default; **Material** is inspired by Material Design 3, **Fluent** by Fluent 2, and **Cupertino** by
Apple's Human Interface Guidelines. Any design works with any theme. Your design is saved to your
account, so it follows you to every browser and device where you sign in.

## What you need

- A Linux server (or any machine) with [Docker Engine and Docker Compose](https://docs.docker.com/engine/install/).
- `openssl`, `bash` and `git`.
- Two DNS names that point at the server, under one parent domain. For example,
  `taylor.example.com` for Taylor OS and `auth.example.com` for sign-in.
- Ports 80 and 443 reachable from the internet, so Caddy can get certificates from
  Let's Encrypt.

The stack runs five containers: Caddy (HTTPS), Authelia (sign-in), PostgreSQL (data), Redis (cache)
and Taylor OS. Only Caddy is exposed.

## Set up

> [!IMPORTANT]
> Upgrading an existing installation? Follow the [operations upgrade runbook](deploy/OPERATIONS.md#upgrades-and-reviewed-ef-migrations)
> **before pulling or starting the new image**. A database created before the new `InitialCreate`
> migration baseline must be dropped and recreated once; its rows don't carry forward. Ordinary
> upgrades from that baseline keep existing data and apply forward migrations. The steps below are
> for fresh installs, which start with an empty database and need no reset.

1. Get the deployment files.

   ```bash
   git clone https://github.com/twsouthwick/taylor-os.git
   cd taylor-os/deploy
   ```

2. Generate secrets. This creates `.env` and a `secrets/` folder. Re-running it keeps existing
   values.

   ```bash
   ./init-secrets.sh
   ```

3. Edit `.env` and set your host names:

   ```ini
   TAYLOR_HOST=taylor.example.com
   AUTH_HOST=auth.example.com
   COOKIE_DOMAIN=example.com
   ```

4. Add yourself as a user. Copy the example file, then replace its name, email and password hash:

   ```bash
   cp authelia/users_database.example.yml authelia/users_database.yml
   docker run --rm docker.io/authelia/authelia:4.39.15 \
     authelia crypto hash generate argon2 --password 'choose-a-strong-password'
   ```

   Use the value after `Digest:` as `password`. Add one entry per person.

5. Start Taylor OS.

   ```bash
   docker compose up -d
   ```

6. Open `https://taylor.example.com` and select **Sign in**.

### Set up two-factor sign-in

Authelia requires a second factor (an authenticator app or security key) for Taylor OS. The first
time you sign in, Authelia asks you to register one and sends a one-time code to confirm it's you.
Out of the box, codes are written to a file instead of emailed:

```bash
docker compose exec authelia cat /config/notification.txt
```

To email codes instead, configure
[SMTP in Authelia](https://www.authelia.com/configuration/notifications/smtp/) in
`authelia/configuration.yml`.

## Everyday use

| Task | Command (from `deploy/`) |
|---|---|
| Upgrade Taylor OS | Follow the [operations upgrade runbook](deploy/OPERATIONS.md#upgrades-and-reviewed-ef-migrations) before pulling or starting a new image. |
| See logs | `docker compose logs -f taylor-os` |
| Stop | `docker compose down` |
| Add a user | Add them to `authelia/users_database.yml`, then `docker compose restart authelia` |
| Remove a user | Delete their entry or set `disabled: true`, then run `docker compose restart authelia taylor-os` |

Restarting Taylor OS revokes its locally stored sign-in sessions, which signs out **everyone**.

The dashboard opens on **Today**, which shows your schedule and Inbox when those features are enabled,
plus jobs that need attention and up to three recommendations. The other dashboard tabs are
**Weather**, **Calendar**, **Tasks**, **Mail**, **News**, and **Messages**, subject to the enabled
features. After them come **Agents**, **Queue**, **Connections**, **Pages**, and **Settings**. **Agents** opens **Activity** by default,
which lists recent agent runs and agent sessions together, newest first. Filter it to **Runs** or **Sessions**, or
use the **Needs attention**, **Runs in progress** and **Live sessions** tiles. **My agents** lists your private and
built-in agents together. Run or duplicate a built-in, or remove it from your list without changing its schedules
or past runs. **New agent → Start from a template** lets you add a removed built-in back or create a private copy.
Open **Schedules** to manage when agents run.

In **Tasks**, pick an account and list to browse or refresh its tasks. Accounts with Tasks access also
refresh automatically every 15 minutes; this only reads tasks and never changes them. To create, edit, complete, or
reopen tasks, grant **Read and change** under **Accounts → Change access → Tasks**. Each change saves
to the selected account and list. If the task changed elsewhere, review the current version before
retrying. If a creation isn't confirmed, refresh and check the list before creating it again.
With GitHub Tasks read access, **Assigned issues** and **Review requests** are read-only lists of up
to 100 of the most recently updated open items each. Items show the repository and any milestone
due date and link back to GitHub. Private items require the separate **Private repositories** grant.

In **News**, add an RSS 2.0 or Atom feed by URL or preview an OPML file before importing it. To keep up
with a reading list that changes, choose **Follow list** with the OPML file's URL: each refresh adds
the feeds newly listed and unfollows the ones removed from it. You can rename, group, pause, or remove
subscriptions; a list's feeds are removed by editing the list or unfollowing it. To follow a site
without knowing its feed address, choose a source helper and type a name or paste a page link: a
YouTube channel or playlist, the Hacker News front page, a GitHub repository (`owner/repo`, for its
releases, tags or default-branch commits), a Mastodon profile (`@user@server`) or a Bluesky handle.
Each suggested feed is previewed before you follow it, and it then behaves like any other feed. If a
site blocks or rate-limits anonymous feed readers, its source shows the usual failure state. Active feeds refresh in the background every 15
minutes by default, or select **Refresh feeds** to queue an on-demand refresh. **Queue** shows
progress and lets you cancel. Select a job to follow its recent log as it runs. Logs expire from the
cache one hour after the last entry for each attempt. **All stories** shows saved feed excerpts and
reports source errors separately, without clearing saved entries when a source fails. In **Grouped
digest**, select **Refresh digest** to ask hosted Copilot to group up to 24 recent saved articles from the
previous 24 hours. The operator must allow hosted agent inference. Follow or cancel the digest under **Agents → Activity**; feed refresh is unchanged.
**What matters** ranks developments by distinct publisher and then latest
coverage. Each statement links to its sources; conflicting reports and excerpt-only sources are
labeled. A failed or canceled digest does not replace the last saved one. Under **Your preferences**, boost or
mute a topic (a word or phrase) or a source (a publisher host such as `example.com`), or use the
**Boost**/**Mute** buttons on a development. Boosted items rank first and each reason names the
preference that moved it. Muted sources still refresh and stay in **All stories**, but their coverage
is left out of What matters; a development mentioning a muted topic is hidden. Remove a preference
to undo it, or **Reset all preferences**.

Choose **Add private feed** for a feed that needs HTTPS Basic or Bearer credentials. For subscriber
articles, choose **Add article credentials** on the subscription and enter the publisher's exact
HTTPS origin. Feed and article access are separate. If access expires, its stories show the feed
excerpt; use **Reconnect** on the subscription. **Revoke** deletes the saved credential and stops
fetching with it. News uses labeled excerpts when full articles are unavailable. Authenticated article text is excluded from remote AI summaries by
default. The grouped digest never sends text retrieved with credentials; it uses public feed
excerpts instead. Content from private and configured internal feeds stays local.

Taylor OS doesn't sign in to publishers. The **Publishers** list in the pane shows configured
publishers and the ones you add, and the digest uses feed excerpts for their articles. For a
publisher with an authorized API, add its token as article credentials on the subscription.

### Back up

Back up these together:

- `deploy/.env` and `deploy/secrets/`. Keep them private.
- `deploy/authelia/` (users, two-factor registrations and sign-in history).
- The PostgreSQL database:
  `docker compose exec -T postgres pg_dump -U taylor taylordb > taylordb.sql`
- The exact Taylor OS image tag or digest running when the backup was taken. If you run `latest`,
  record the running image's digest before pulling another image.

`secrets/dataprotection.pfx` encrypts Taylor OS's sign-in and stored keys. If you lose it, everyone
is signed out and previously protected data can't be read.

Redis needs no backup. It holds only cached copies that Taylor OS fetches again when they're gone.
To restore, see [Backup and recovery](deploy/OPERATIONS.md#backup-and-recovery).

### Cache (Redis)

Taylor OS keeps short-lived copies of content it can fetch again (such as calendar agendas and email
bodies) in Redis, so it doesn't refetch them on every view. Jobs, sync state, classifications,
embeddings, pending mailbox operations, tokens and keys always stay in PostgreSQL. Credentials,
cookies and authorization headers are never cached.

- **Provisioning.** The compose file runs a dedicated `redis` container on the internal Docker
  network, with no published port, no persistence (`--save ""`, `--appendonly no`) and no data volume.
  Don't share it with other applications. Taylor OS works without it: if Redis is down or drops an
  entry, Taylor OS fetches from the source again and logs a warning (then skips Redis for 30 seconds).
- **Access control.** `init-secrets.sh` generates `REDIS_PASSWORD` in `.env` and
  `secrets/redis-users.acl`. The default user is disabled. Taylor OS signs in as `tayos`, which can
  only use keys under `tayos:*` and can't run admin or dangerous commands (`FLUSHALL`, `FLUSHDB`,
  `CONFIG`, `KEYS` and others). Don't rely on Redis database numbers for separation.
- **Sizing and memory limit.** `REDIS_MAXMEMORY` (default `256mb`) caps the cache, and
  `REDIS_MEM_LIMIT` (default `384m`) caps the container with headroom for Redis itself. 256 MB holds
  thousands of email bodies and agendas, which is plenty for a household. Raise both together, and
  keep `REDIS_MEM_LIMIT` at least 1.5 times `REDIS_MAXMEMORY`.
- **Eviction.** `allkeys-lru`: when the cache is full, Redis drops the least recently used entries.
  Every entry also has a time to live (at most 15 minutes for email bodies, an hour for agendas and
  six hours for public web pages).
- **Encryption.** Private content is encrypted with Taylor OS's Data Protection keys before it reaches
  Redis, so a Redis dump alone is unreadable. Someone with both the key ring and
  `secrets/dataprotection.pfx`, or control of the running app, can still read it. If Redis runs on
  another machine or network, enable TLS (`ssl=true` in the connection string) and keep the ACL user.

## Configuration

The compose file sets these for you. Change them only if you run Taylor OS differently.

| Setting | What it does |
|---|---|
| `ConnectionStrings__taylordb` | PostgreSQL connection string. |
| `ConnectionStrings__cache` | Optional Redis connection string for the [cache](#cache-redis). Without it, Taylor OS caches in memory only. |
| `TAYOS_OIDC_AUTHORITY` | Sign-in provider URL. Must use `https`. |
| `TAYOS_OIDC_ISSUER` | Issuer the provider puts in its tokens. Usually the same as the authority. |
| `TAYOS_OIDC_CLIENT_ID`, `TAYOS_OIDC_CLIENT_SECRET` | Taylor OS's client registration with the provider. |
| `DataProtection__CertificatePath`, `DataProtection__CertificatePassword` | Certificate (PFX with an RSA key) that encrypts stored keys. Required. |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | Trusts the `X-Forwarded-Proto` header from the reverse proxy. Only enable it when Taylor OS can't be reached except through the proxy. |
| `AllowedHosts` | Host names Taylor OS answers to. |

Outlook, Gmail, Copilot and the semantic index are optional. Add their settings to `.env` to turn
them on; the compose file passes them through. [OPERATIONS.md](deploy/OPERATIONS.md) has the full
provider matrix, OAuth redirect URIs and consent, secret rotation, onboarding, retention, recovery,
upgrades, monitoring and network access.

Opening a protected page while signed out starts sign-in with your configured provider
automatically. If no provider is configured, Taylor OS shows a sign-in unavailable message.

Users are identified by the provider's issuer and subject, not their email address. Changing a
user's email keeps their data. Changing `AUTH_HOST` (the issuer) or resetting Authelia's database in
`authelia/db.sqlite3` gives everyone a new identity with empty data.

### Use your own reverse proxy or sign-in provider

Taylor OS works with any OpenID Connect provider that supports the authorization code flow with
PKCE. Register a confidential client with:

- Redirect URI `https://<taylor host>/signin-oidc`
- Scopes `openid`, `email` and `profile`
- Client authentication `client_secret_post`
- The `email` claim included in the ID token

Then set the `TAYOS_OIDC_*` values above. Taylor OS listens on HTTP port 8080 inside the container;
your proxy must terminate HTTPS, pass the original `Host` header, set `X-Forwarded-Proto`, and
support WebSockets. Taylor OS must be able to reach the provider's HTTPS URL and trust its
certificate.

## Troubleshooting

- **"Sign-in is unavailable because Taylor OS has no valid OIDC configuration."** One of the
  `TAYOS_OIDC_*` values is missing or isn't an `https` URL. Check `docker compose logs taylor-os`.
- **"Taylor OS could not verify this sign-in."** The issuer or client doesn't match. Make sure
  `AUTH_HOST` hasn't changed since you ran `init-secrets.sh`, and that the Authelia logs show no
  client errors.
- **Authelia won't start.** Run `docker compose logs authelia`. A missing
  `authelia/users_database.yml` is the most common cause.
- **Taylor OS exits at startup about `DataProtection:CertificatePath`.** The certificate isn't
  mounted or the password in `.env` doesn't match. Re-run `./init-secrets.sh`.
