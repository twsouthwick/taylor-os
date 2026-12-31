# Data and persistence

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

## Current user and persistence

Entry points hand code the user they opened, so components, endpoints and handlers don't resolve it
from DI:

- **Blazor.** `TayOsUserBoundary`, the app's interactive root (`App.razor` renders it and it renders
  `Routes`), cascades the signed-in owner's `ITayOsUser` with `IsFixed="true"`. Components take `[CascadingParameter] ITayOsUser User`; panes inherit
  `PaneComponent.User`. Static and prerendered pages use the request's user, so they render without
  a loading state. An interactive circuit opens its own user behind a loading state, or before its
  first render when it continues a prerender, and disposes it when the circuit ends.
  `CircuitCurrentUser` only verifies the circuit's owner: it keeps the first owner, rejects a change,
  and dispatches no circuit event until the latest authentication state is verified.
- **Requests.** Middleware opens the signed-in owner's user, sets it with
  `HttpContext.Features.Set<ITayOsUser>(…)` and disposes it after the request. Read it with
  `HttpContext.GetTayOsUser()`.
- **Jobs.** The worker opens the job owner's user around each handler; handlers read it only from
  `JobContext.User`.

Don't accept a caller-provided owner ID to select a user's data. User feature links construct stores
with the handed user's [`IUserData`](../../src/TayOs.Plugins/TayOsDbContextBase.cs); stores open and
dispose a context per operation. The data feature binds its owner to the context;
EF query filters restrict reads of owner-scoped entities and `SaveChanges` stamps or validates
their owner on writes. Every entity with an `OwnerId` implements `IOwnedEntity`, which gets the named
`owner` query filter (a test fails otherwise), and its `OwnerId` is a concurrency token unless the key
includes it, so updates and deletes match the owner too. The factory returns `TayOsDbContextBase`; platform
stores in `TayOs.Data` use the internal `CreatePlatformDbContextAsync()` to get the same instance as
`TayOsDbContext`. Use resource keys such as a connection alias or job ID within that scope;
don't add an owner parameter to a normal store API or bypass those filters.

The user carries the owner's features, such as `user.Accounts` and `user.Feeds`, built by the
`IUserFeatureContext` chain. `ITayOsUser`, `IUserData` and `IUserChanges` aren't injectable:
pass the user explicitly or use the features already bound to it. Don't use `IHttpContextAccessor`
to recover an ambient owner. See [Feature hosts and feature chains](features-and-chains.md#feature-hosts-and-feature-chains).

Code that is handed an owner opens the user explicitly with the singleton
`TayOsUsers.OpenAsync(owner, ct)`, or `IOwnerScopeFactory.OpenUserAsync(ownerId, ct)` from a
module's system work. The result is an `IAsyncDisposable` `ITayOsUser`; dispose it when the work
completes to release the resources its feature hosts registered, then its service scope. Before the
user chain runs, the platform seeds two owner-bound features: `user.Data` (`IUserData`, which opens
contexts with the owner set) and `user.Changes` (`IUserChanges`, which watches that owner's change
topics). They stay bound to the user's owner whichever scope reads them.

Cross-owner work such as claiming jobs or retention uses owner-agnostic system services, such as
`ISystemDbContextFactory`, that take any owner ID they act on explicitly. `CreateSystemScopeAsync()`
opens a scope bound to no owner: it has no `TayOsUser` and can't open a user context. When a
scheduler finds work for one owner, open that owner's user from the owner ID the
system query returned before calling ordinary stores. Never substitute an empty GUID for an owner.

## Sign-in and ownership

Sign-in uses OpenID Connect (authorization code with PKCE). The host reads
`TAYOS_OIDC_AUTHORITY`, `TAYOS_OIDC_ISSUER`, `TAYOS_OIDC_CLIENT_ID` and `TAYOS_OIDC_CLIENT_SECRET`
from its startup configuration; deployments supply them as environment variables.
Both URLs must use HTTPS. The validated issuer and subject map to a local
owner; all dashboard data, jobs and Blazor circuits are scoped to that owner. Email is display
metadata only.

Outside Development, the app also requires `DataProtection__CertificatePath` (and usually
`DataProtection__CertificatePassword`) to encrypt the Data Protection key ring stored in PostgreSQL.

`image_handle_keys` is the other ownerless table: the shared keys that sign private image handles, one per 30-day period, protected with Data Protection. Only system scopes read or add them; replicas insert a period's key with `ON CONFLICT DO NOTHING` and re-read the winner, and retired keys are pruned.

## Adding migrations

**Second one-time database reset ([#920](https://github.com/twsouthwick/taylor-os/issues/920)).**
The squashed `InitialCreate` migrations replace the baselines from the
[first reset (#469)](https://github.com/twsouthwick/taylor-os/issues/469). Local and hosted Taylor OS
databases from before this squash must be dropped and recreated, even if they already went through
the first reset. There is no in-place upgrade and no rows are retained. For the default local
AppHost, stop and restart it to get fresh disposable PostgreSQL. If you configured persistent
PostgreSQL, stop the app and drop and recreate only its Taylor OS database. See the
[hosted reset instructions](../../deploy/OPERATIONS.md#upgrades-and-reviewed-ef-migrations).

Before making schema changes in a worktree, create the ignored `.tayos-test-db` marker at the
checkout root for local extension tooling. Use `aspire start --isolated` to verify the app with
its own PostgreSQL container; never use a shared database to test migrations.

The platform baseline creates only platform tables in PostgreSQL's `public` schema; every plugin
baseline creates its own tables in its own schema. Keep these baselines and all later shipped
migrations unchanged. Add named migrations on top of the baseline for the context whose schema
changes. For example, for a platform change, run from the repository root:

```powershell
dotnet tool restore
dotnet ef migrations add <MigrationName> --project src/TayOs.Data.Postgres --startup-project src/TayOs.Data.Postgres --context TayOsDbContext --output-dir Persistence/Migrations
```

The design-time factory (`TayOsDbContextDesignFactory`) doesn't connect when scaffolding or
checking snapshots. CI checks the platform model and every registered plugin migrations context
without a database. `DatabaseMigrator` is the only migration runner; it applies the platform first
and then the registered plugins in dependency order.

## Database model plugins

A provider or module that needs its own tables uses the `TayOs.Plugins` SDK:

1. Implement `IDbModelBuilderPlugin` with a stable `Name`, an optional `Schema`, any plugins it
   `DependsOn`, and `Configure(ModelBuilder)` for its entities. Entities with an `OwnerId` implement
   `IOwnedEntity`, so they get the owner filter, owner stamping and the cross-owner write check like
   platform entities. A plugin entity may reference platform tables such as `AccountConnection`
   (`account_connections`); a platform entity can't reference a plugin entity, and a plugin can't
   reference or configure another plugin's entities (each plugin runs alone first to find the entities it
   configures, and two plugins configuring one entity fails the model build).
2. Expose entities as C# extension properties on `TayOsDbContextBase`, for example
   `extension(TayOsDbContextBase db) { public DbSet<Note> Notes => db.Set<Note>(); }`. Don't add
   `DbSet` properties to `TayOsDbContext`.
3. Register it with `tayOs.AddDbModelPlugin<TPlugin>()` in the provider or module's builder extension. That adds the plugin to the user contexts'
   model and registers an `IDatabaseMigration` that supplies its context to `DatabaseMigrator`.
   The runner applies it after the platform migrations and the plugins it depends on.
4. Add a named `PluginMigrationsDbContext` subclass and register its factory by plugin name in
   [`PostgresPluginMigrations`](../../src/TayOs.Data.Postgres/Persistence/PostgresPluginMigrations.cs). The factory
   uses the module model registered by the startup host, so the database provider doesn't reference the module.
   Generate and freeze migrations in that context's subdirectory of `Persistence/Migrations`.
   Each plugin keeps its `__ef_migrations_<name>` history table in its own schema, and the platform
   snapshot excludes its tables. Include new contexts in the CI pending-model check.

Use `src/os-web` as the startup project for plugin migrations. For example, to scaffold a Mail migration
(no database connection is required):

```powershell
dotnet ef migrations add <MigrationName> --project src/TayOs.Data.Postgres --startup-project src/os-web --context MailMigrationsDbContext --output-dir Persistence/Migrations/Mail
```

Use `AsJson()`, `AsIdentityAlways()`, `AsVector()`, `WithRowVersion()` and `AsOrdinal()` to express storage
needs without PostgreSQL types or APIs in a plugin. `TayOs.Data.Postgres` maps them to `jsonb`,
generated-always identity columns, pgvector, `xmin` and `C` collation, respectively. Use the SDK's
database operation and failure-detection contracts for provider-specific behavior.

`tests/TayOs.Testing.Plugin` and `tests/TayOs.Testing.Postgres` show a separate test model and
provider-specific migrations assembly. `TayOsDbContextDesignFactory` generates platform migrations
without any plugins.

`TayOs.AI` owns `ai.copilot_sessions` and `ai.copilot_session_events`, with its own
`ai.__ef_migrations_ai` history. Its model depends on `jobs`, so its `InitialCreate` adds the foreign key
from each session to its job (cascading on delete). The platform and Jobs reach sessions only through generic hooks:
`IJobAttemptObserver` ends an attempt's running sessions in the transaction that finishes the job,
`IAccountRemovalObserver` deletes sessions that may hold a removed connection's mail, and an `IRetentionPolicy`
prunes ended sessions.

`TayOs.Calendar` owns `calendar.settings` and the encrypted `calendar.change_plans`, with its
own `calendar.__ef_migrations_calendar` history. Calendar events live only in the shared cache.

`TayOs.Tasks` owns the `tasks.sources`, `tasks.lists` and `tasks.items` tables, with its own
`tasks.__ef_migrations_tasks` history. Queue `TaskJobKinds.Refresh` for an owned connection.
Providers implementing `ITaskReadFeature` return complete results or fail; a failed refresh keeps
the last good data, while a revoked or replaced grant cannot serve it. The Tasks user link creates
the module's stores for each user and sets them as `user.Tasks`; nothing resolves them from DI.
Its persistence sits behind Core's owner-scoped `ITaskMutationStore`, which checks fences under the
owner lock and saves, while the module's internal `TaskWritePolicy` decides each change's outcome.
An `ITaskMutationStore` registered before `AddTasks()` replaces the PostgreSQL store, as
`TayOs.Tasks.Tests` does with `InMemoryTaskMutationStore`.
`user.Tasks.Snapshots` supplies the saved lists, last-good time and source status without making
provider reads, and Tasks jobs read the same stores from `JobContext.User`. Watch
`TaskChangeTopics.Sources()` and account changes when displaying that data.

`TayOs.Photos` owns `photos.memory_sources` and `photos.memories`, with its own `photos.__ef_migrations_photos`
history. Each account with Photos read access keeps one set of "On this day" memories: the date and time of its latest
sync attempt and that attempt's status, the date it last synced for, the grant revision it was read through and at most 10
years of 4 photo keys and placeholders each, replaced wholesale by each successful sync. No URLs, server addresses,
people or places are stored. `PhotosJobKinds.SyncMemories` runs hourly through `AddAccountSync` and reads the provider's
`IPhotoMemoriesFeature` only when the owner's date (in their display time zone, otherwise UTC) differs from the latest
attempt's, so a successful, throttled or rejected read happens at most once a day. After the provider was unavailable
(a transient failure), the same date is read again once six hours have passed since that attempt. A reconnect gives the
account a new revision, so it can be read again the same day; a reconnect or a revoked grant hides the saved set. Persistence sits behind Core's owner-scoped `IPhotoMemoryStore`; an
`IPhotoMemoryStore` registered before `AddPhotos()` replaces the PostgreSQL store, as `TayOs.Photos.Tests` does with
`InMemoryPhotoMemoryStore`.

The Photos pane reads albums and photos on demand through `user.Features.Get<IUserPhotoLibrary>()`, which calls the
account's `IPhotoLibraryFeature` and saves nothing to the database. Album lists and pages (IDs, names, counts, photo keys,
kinds, dates and placeholders) are cached for five minutes in the shared cache's `photo-listing` feature, scoped to the
connection and its cache generation, so a reconnect or revoked grant makes them unreachable. Reads are bounded by
`PhotoLibraryLimits`: 60 photos a page, 50 pages (3,000 photos) a collection and 500 albums.

User-initiated writes pass the snapshot's `TaskSourceKey` and the selected list or task (and its
version for existing tasks) to `user.Tasks.Mutations`. The provider's write feature prepares its token
before the owner lock, then sends one request under the lock with no retry. An unconfirmed outcome
requires a fresh read, never a replay. Date-only values never shift; classify timed values with
`TaskDue.InTimeZone`. A timed value can be kept unchanged or replaced with a date-only value or
no due date, but never sent as a timed write.

Sources with no provider registration for Tasks write access appear as **Read-only source** in Tasks
and on Today, with no change-access link. A provider that supports writes still requires the owner's
write grant and a bound write feature before any change.

Google Tasks binds both features from `GoogleAccountFeatures`, covered by `tasks.readonly` (read) and
`tasks` (write). Reads page through every list and task, including tasks assigned from Docs or Chat,
skip deleted and hidden tasks, and read `due`
as the date it names, since Google keeps no time of day. Edits patch only the changed title, notes or
due date (completion sets `status`), so subtasks, links, assignment, deadlines and position stay as
Google has them, and send the task's etag as `If-Match`. A 409 or 412 returns the task as Google has it
now as a conflict; a 401 needs a reconnect and a 403 means the grant lacks Tasks write access, including when the conflict re-read is rejected.

`TayOs.Mail` owns the Inbox, triage, cleanup, digest, embedding, mail settings and mailbox tool
tables in the `mail` schema, with its own `mail.__ef_migrations_mail` history. Its `InitialCreate`
creates the pgvector extension and the 1536-dimension HNSW index. Raw SQL in the
module names its tables with the `mail.` schema. The platform reaches mail only through generic
hooks: job registrations (lanes, coalescing and admission policies), `IAccountReconnectObserver`
for a replaced grant, `IJobCompletionObserver` and account feature links; no platform query
reads a mail table.

The Mail user link creates the module's stores, syncs and agent scope and tool for each user, bound to
that user, and sets the read APIs as `user.Mail` (`IUserMail`). Mail's jobs read the same stores from
`JobContext.User`, and the Today Paper contribution reads them from `PaperReadContext.User`. Owner
locks, write fences, approvals and capability checks stay in the stores at write time. A decorator
link at a positive order can replace one of the user's read APIs, as the tests' `UserMailOverrides`
does. The DI registrations of the Core read interfaces only forward to the scope's user for host
pane inputs that still resolve them, and go away when those inputs take the user explicitly.

`TayOs.Agents` owns private agent definitions and revisions and agent schedules in the `agents` schema, with its own
`agents.__ef_migrations_agents` history. Runs themselves are jobs and live in `jobs.jobs`.

`TayOs.News` owns subscriptions, entries, OPML lists, publishers, credentials, preferences and the
grouped digest in the `news` schema, with its own `news.__ef_migrations_news` history. The platform reaches News only through generic
hooks: job registrations and the `RefreshNews` admission policy, which saves the owner's active
feeds and lists in the job payload, and the `AgentWorkflow` registration through which host agent
runs admit and run the News digest. Its `ResultProjector` maps the saved `NewsDigest` to the text and links agent run
history shows, so `TayOs.Agents` never decodes it; workflows without a projector use the standard summary.
News also registers the `tayos.news` read tool and its feed scope. Feed providers keep their own state: News calls each registered
`IDbFeedStateCleanup` in the transaction that removes a feed or list, so `TayOs.Provider.Rss` needs no
foreign key to a News table.

`TayOs.Traffic` owns `traffic.cameras`, with its own `traffic.__ef_migrations_traffic` history. Camera providers
register each `ITrafficCameraCatalog` and `ITrafficSnapshotReader` with `TryAddEnumerable`, and the host adapts
`user.TrafficCameras` and every registered catalog to the Traffic cameras group in Connections in `TrafficPaneSource`. A saved
camera's `Source` is its provider ID and selects its catalog and snapshot reader; a camera whose source is no longer
registered shows as unavailable and can still be removed. Search, route browsing, the map and nearby results combine every
catalog the owner can use, each checked on its own: a source that's off or can't be read gets its own notice and doesn't
block the others. Every result and saved camera shows its source's name, route groups keep source-scoped opaque IDs, and
groups are labeled with their source when more than one source lists them. Shared Traffic code never names a provider.
The Traffic cameras group in Connections claims
providers declaring `ITrafficCameraCatalog` in their capabilities or setup capabilities. A catalog is read when the
owner searches, browses, maps, or saves a camera there, or has saved places for nearby results. When the provider
supports browsing, **Browse by route** lists its groups and counts from the same cached catalog as search. A selected
group keeps catalog order and can be scrolled past the 25-result search limit. **Map** plots cameras with coordinates
using a local outline, with zoomable
clusters and no tile service or snapshots. The host also shows the ten nearest cameras within 25 km of each saved
weather place. All views use the same provider opt-in and 12-camera saved limit. WSDOT joins coordinates from its
public KML feed by camera ID; the RSS still determines which cameras are listed. The feeds are shared, with independent
24-hour refreshes and last-good copies, so unavailable locations don't prevent searching or browsing by route.
Saved cameras their catalog no longer lists are marked and can still be removed.

The **Traffic** pane, registered after Weather, shows each saved camera's current snapshot in saved order through its
source's `ITrafficSnapshotReader`, which the same `TrafficPaneSource` adapts. Cameras from a source that's off are left
out with a notice. It's shown once the owner has saved a
camera. `TrafficTab` re-reads snapshots every two
minutes on the injected `TimeProvider` and on **Refresh**. The provider decides whether a read reuses its cached copy. Providers build their snapshot
cache on `TayOs.Plugins.PublicImageCache`, each with its own image host allowlist and route prefix, so
WSDOT snapshots are reused for at most 60 seconds per image URL (less when `max-age` is shorter, never for `no-cache`),
then revalidated with `If-None-Match` and `If-Modified-Since`. A `no-store` response, a blocked or failed fetch, a
non-image or SVG body, or one over 2 MB is unavailable and remembered for 60 seconds. Downloads have a 10-second deadline,
at most four run at once, and the shared cache holds about 32 MB. Capture time is the snapshot's `Last-Modified`, never the
RSS `updated` stamp; the pane marks a snapshot stale after 10 minutes or when the capture time is unknown. Each card shows
its own source's `TrafficImageCredit` (for WSDOT, a link to its camera page) and only snapshots, never video.

`TayOs.Mountains` owns `mountains.resorts`, with its own `mountains.__ef_migrations_mountains` history. Each owner can
save up to 12 resorts with a name, coordinates, optional elevation in metres and an optional `https` conditions link.
The host adapts `user.SkiResorts` to the Ski resorts group in Connections and the **Ski** pane in `SkiPaneSource`. Connections adds
resorts through Core `IWeatherPlaceSearch`, so `TayOs.Mountains` doesn't reference `TayOs.Weather`; renaming changes
only the display name. `SkiConnections` describes the saved resorts for Connections, reusing the tab's
add, rename and remove controls. The Ski pane, registered after Traffic, is shown once the owner has saved a resort and lists a
card per resort in saved order with its elevation, in feet when the owner's Weather unit is Fahrenheit and in metres
when it's Celsius (otherwise from the browser's region), and its conditions link.

`TayOs.Traffic` also owns `traffic.preferences`, one row per owner, whose `NearbyResortCameras` choice is off until the
owner turns on **Show nearby traffic cameras on ski resorts** in the Traffic cameras connection's add flow and
camera catalog in Connections (shown when the Mountains module is registered). Traffic binds `INearbyTrafficCameras` on each saved resort while a camera catalog is registered,
without reading anything. While the choice is off, reading it returns a turned-off result without checking providers or
reading any catalog, locations feed or snapshot, and the resort card links to turn it on. Once it's on and the card is
shown, it lists up to four located cameras within 25 km, nearest first, from every
catalog the owner has enabled, and reads each one's snapshot through the provider's `ITrafficSnapshotReader.ReadListedAsync`
and the same validated image route as the Traffic pane. That read serves cameras the catalog lists without requiring the
owner to save them; the provider still fetches only its catalog's image host. The card re-reads on the Traffic pane's
schedule (`TrafficSnapshot.RefreshInterval`), marks snapshots stale after `TrafficSnapshot.StaleAfter`, shows each source's
credit, license link and per-camera credit, and links to the Traffic cameras connection's add flow; cameras can't be saved from the card. A catalog whose locations feed
can't be read counts as unavailable rather than empty.

`TayOs.Weather` owns `weather.places` and `weather.preferences`, with its own
`weather.__ef_migrations_weather` history.
The host adapts the module's contracts to Weather pane inputs in `WeatherPaneSource`. The forecast
feature's credit travels on the pane's report and is shown in the Weather pane's **Data sources**
block, alongside any alerts, radar and place search sources in use. The Today card and the Paper
show the forecast without carrying the credit. See [weather place links](features-and-chains.md#weather-place-links) for binding and reads.

The Weather pane shows one tab per saved place, starting with the default and remembering the last
place viewed in the browser. Active alerts come first, then current conditions, the forecast and
radar, in one column at every width. Its single **Refresh** action queues one owner-scoped
`RefreshWeather` job (`WeatherReadings.cs`, lane `:weather`, coalescing same-kind requests) that reads
every saved place's forecast, alerts and radar. The module's `LatestWeatherLink` (order 100) wraps each
place's features to record the latest successful read or failure per owner and place in memory, and
binds `ILatestWeatherFeature`. The job publishes `WeatherChangeTopics.Readings` after each place, and
the pane and the Today card read those readings through `ReadLatestAsync` before any live read.
Connections › Weather places offers search only when an owner has enabled a registered place-search
provider. A save sets the new place as the default if there is no default, in the same owner-locked
write. It requests the same refresh job, which coalesces with any active refresh. The job checks once
for places saved during its initial pass and reads those too. Until readings
arrive, the Weather pane and Today distinguish a pending forecast from a completed read with no temperature.
A radar reading is served for an hour at most, since its image URLs expire with the provider's frame cache. Readings don't
survive a restart; the pane then reads live as before.
`WeatherRadarView` loops the cached frames itself on the injected `TimeProvider`, with a short hold on the latest frame. The
frame images carry their own timestamps, so the card adds no time text; the map itself is the button that pauses and resumes
the loop. Its `weather/radar.js` module reports reduced-motion preference, which starts it paused,
and stops the loop while the card is off screen or the tab is hidden.

`TayOs.Today` owns `today.paper_schedules`, with its own `today.__ef_migrations_today` history.
Curated editions stay in job results. The paper learns which calendar accounts lack read access through
Core's `IConnectedAccountAccessGaps`, which the host supplies because it owns provider configuration.

## Feed sources and RSS state

See [feed hosts and keyed entries](features-and-chains.md#feed-hosts-and-keyed-entries) for binding, previews and reads.
The refresh job rereads the keyed entries so it can process feeds followed by an OPML list in the
same run. If a feed's stored credential revision differs from the bound revision, as after a
reconnect on another instance, the job rebinds before reading and saves only against the revision
the entry was bound with.

`TayOs.Provider.Rss` parses the document and supplies an opaque pending state update. Both news stores
apply it on their user context in the transaction that saves the read. The RSS provider ignores
cached state from earlier credential revisions, and its `IDbFeedStateCleanup` removes the state when
the source is unfollowed.

The frozen RSS baseline is separate from the platform baseline. It owns `rss.rss_feed_state`
and the history table `rss.__ef_migrations_rss`; `builder.TayOs.AddRss()` registers the provider
and the model plugin. Add later RSS migrations in `src/TayOs.Data.Postgres/Persistence/Migrations/Rss`.
They run after the platform
migrations for the `owners` table RSS references.

## Feed source helpers

A source helper finds feeds for a site from what the owner types, such as a short name or a page
URL, so the owner doesn't need the feed address. Implement `IFeedSourceHelper` from
`TayOs.Core/Feeds` in the provider that knows the site, and register it in that provider's `Add…()`
with `builder.TayOs.AddFeedSourceHelper<T>()` from `TayOs.Plugins`. Give it a stable, unique `Id`,
a `Title` the owner chooses it by, and the input box's `Prompt` and `Placeholder`. Registration
order is display order; a later helper with an existing ID is ignored.

`ResolveAsync(input, pages, ct)` returns `FeedSourceResolution.Found(candidates)`, each a feed
address with a label, or `FeedSourceResolution.Failed(message)` with a message that says what the
owner can change. If the helper needs a lookup, it reads one page through `pages`
(`IFeedSourcePageReader`), which applies News's SSRF, robots, size and timeout rules. Don't use
an `HttpClient`.

The News sources group in Connections lists the registered helpers generically and shows nothing extra when
there are none. News checks every candidate like a typed feed URL and shows a blocked address as
unusable, and the preview fetch applies the same outbound policy as any feed. When no feed is found, News shows an actionable message. Choosing a
candidate runs the unsaved preview chain. The feed is followed through the usual
`INewsSubscriptionStore.AddAsync` only when the owner confirms the preview. A followed result is
an ordinary feed subscription, so nothing site-specific is stored.

`TayOs.Provider.Rss` keeps its site helpers in `SourceHelpers/`, one file per site, and registers
them in `AddRss()`. The YouTube helper maps `/channel/UC…` links and playlist (`?list=`) links
straight to `https://www.youtube.com/feeds/videos.xml?channel_id=…` or `?playlist_id=…`. For a
`@handle` or custom channel link it reads the channel page once and takes the channel ID only from
the page's canonical link or channel metadata; if that fails, it asks the owner for the channel's
`/channel/UC…` link. No API key or sign-in is used.

To follow Washington State Department of Transportation press releases, choose **WSDOT news**
in News settings under **Find a site's feed** and enter `WSDOT` or `https://wsdot.wa.gov/`.
The helper resolves the official `https://wsdot.wa.gov/rss.xml` feed without looking up a page.
Select the candidate to preview it, then confirm **Follow feed**. It uses the same feed policies
as a directly entered RSS URL.

The Hacker News, GitHub, Mastodon and Bluesky helpers map input to feed
addresses without a lookup request, so they never call `pages`:

| Helper | Accepts | Candidates |
|---|---|---|
| Hacker News | `front page`, `hn` or the `news.ycombinator.com` front page link | `https://news.ycombinator.com/rss` |
| GitHub repository | `owner/repo` or a `github.com` repository link | `releases.atom`, `tags.atom` and `commits.atom` (the default branch) under `https://github.com/{owner}/{repo}` |
| Mastodon | `@user@server` or a profile link (`/@user`, `/users/user`, `/@user@home.server`) | `https://{server}/@{user}.rss` on the home server |
| Bluesky | a handle, a bare name (read as `name.bsky.social`), a `did:plc:` or `did:web:` DID, or a `bsky.app/profile/…` link | `https://bsky.app/profile/{handle}/rss` |

Input that looks like a link must use HTTPS on the default port and carry no user name or password.
Names are checked against each site's allowed characters, server names and handles must be public
DNS names (not IP addresses, single labels or a last label that starts with a digit), and invalid input gets a message that says what to
change. Limits: Hacker News publishes a feed only for its front page; GitHub's commits feed follows
the default branch only; Mastodon servers can turn off profile RSS. These helpers get no robots.txt
exemption (see below), so a site whose robots.txt disallows its feeds fails the preview, and a site that
rate-limits or blocks anonymous reads shows the existing failure or paused state with the usual
refresh spacing. There's no Reddit helper: Reddit stopped serving RSS feeds on November 13, 2026.

#### Robots exemptions

News checks the publisher's robots.txt before every fetch. Some publishers serve feeds to feed
readers while their robots.txt disallows those addresses. The provider that knows the publisher can
declare its feed addresses with `builder.TayOs.AddFeedRobotsExemption(prefix)` from
`TayOs.Plugins`. The prefix is an HTTPS address with a path and no query: a path that ends in `/`
covers every path under it, and any other path covers only that path. Matching uses the exact
origin. Only the robots check is skipped. The SSRF, private-network, credential, size, timeout and
spacing rules still apply, and News checks robots.txt again after a redirect off an exempt address.
`AddRss()` declares only `https://www.youtube.com/feeds/videos.xml`, because YouTube's robots.txt
disallows `/feeds/videos.xml`. Channel pages the helper reads still go through the robots check.
