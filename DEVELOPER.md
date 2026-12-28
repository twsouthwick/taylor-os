# Developing Taylor OS

For self-hosting, see [README.md](README.md).

## Developer quick start

1. Clone the repository and open a terminal at its root. Install the [prerequisites](#prerequisites).
2. Build the dashboard and run the database-free unit suite:

   ```bash
   dotnet build src/os-web/os-web.csproj --nologo
   dotnet test taylor-os.slnx --filter 'Category!=Integration'
   ```

3. [Start the AppHost and sign in](#run-locally). Start with development Authelia and no
   connected accounts. Add an [optional integration](#configure-optional-integrations) only
   if your work needs it; tests use fake providers, not real accounts.
4. Use the [architecture decisions](#architecture-decisions) to choose the right project and the
   [test guide](tests/os-web.Tests/README.md) to select targeted checks. The extension points are
   [panes and Today cards](#dashboard-panes), [durable jobs](#durable-jobs), and
   [connected-account providers and features](#connected-accounts-and-features), and
   [modules](#adding-a-module).

## Repository layout

| Path | What it is |
|---|---|
| `src/os-web` | The Blazor Server host (`TayOs.dll`): routes, dashboard shell, authentication and authorization, and composition. It's the only production project that references platform services, modules and providers. `Services` holds only host concerns (sign-in, OAuth, current user, owner sessions, shared cache, HTTP policy, origins and composition), and each `Components/Panes/<Pane>` folder holds only that pane's input adapter. The host declares no feature code; see [assembly layering](#assembly-layering). |
| `src/TayOs.Agents` | Agent runs: the run job and its admission, tool bindings and source access, the built-in catalog and Daily Briefing, private agents, cron schedules, card output and the `agents` schema. Only references Core, `TayOs.Plugins` and its own packages (`Microsoft.Extensions.AI` for the model); registers through `builder.TayOs.AddAgents()` and exposes only the Core agent contracts in `TayOs.Services.Agents`. It uses the read tools and scope providers registered by modules, so any optional source module can be left out. Only the host references it. |
| `src/TayOs.AI` | Copilot and AI services: the Copilot SDK adapter, the `IChatClient` and `IEmbeddingGenerator` registrations, and Copilot session journaling with its `ai` schema model. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddAI()`. Only the host references it; modules depend on `Microsoft.Extensions.AI` abstractions instead. |
| `src/TayOs.Calendar` | Calendar sync, the encrypted agenda cache, preview and apply jobs, and the calendar schema. Its owner link binds the settings and preview stores, `user.CalendarAgenda` and `user.CalendarAgentScope`; jobs use the stores on `JobContext.User`. The existing pane, Paper and agent registrations forward to those user features. Only references Core and `TayOs.Plugins`; it works with any account provider that binds calendar features. |
| `src/TayOs.Tasks` | Owner- and connection-scoped task snapshots, refresh jobs, user-initiated writes, and a read-only Today Paper contribution. The Paper includes up to four incomplete overdue or due-today tasks from saved snapshots; the contribution never sends task text to the model. It works with any account provider that binds Tasks features. Its user link adds `user.Tasks`. |
| `src/TayOs.Mail` | The Inbox: sync and its schedule, automatic triage and briefings, classification and summaries, cleanup previews and apply, the Messages digest, the semantic index, mailbox operations, the HTML-to-text conversion that connected accounts' mail features use for message bodies, and the `mail` schema. Only references Core, `TayOs.Plugins` and its allowlisted packages (such as AngleSharp); it registers through `builder.TayOs.AddMail()` and exposes only Core interfaces. Its user link adds `user.Mail`. |
| `src/TayOs.News` | News: owner-scoped feed subscriptions and followed OPML lists, refresh and its schedule, public fetching with the SSRF policy and robots handling, article reading, publisher sign-in, the News digest agent and the `news` schema. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddNews()` and exposes only Core interfaces. Only the host references it. |
| `src/TayOs.Today` | The Today Paper's curation: the edition built from saved sources, the `CurateTodayPaper` job, its daily schedule and admission policy, and the `today` schema. Reads mail, calendar, News and weather only through the Core contracts those modules register (`ISavedTodayInbox`, `ICalendarAgenda`, `INewsGroupedDigestReader`, `IDailyWeather`) and shows a section as disabled when its module isn't added; reaches the model only through `IChatClient`. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddToday()`. The host keeps the Today Paper page and the Today pane input adapter. |
| `src/TayOs.Weather` | Saved weather places, the °C/°F preference and the default place behind the Today weather summary, in the `weather` schema. Its owner link adds each opened user's store, Core's `IWeatherPlaces` (`user.SavedWeatherPlaces`), and `IDailyWeather` (`TayOs.Services.Weather`, `user.DailyWeather`), the default place's forecast for one date in the owner's unit, which the Today Paper reads from the place's `IForecastFeature`. It also adds `user.WeatherPlaces`, which builds each saved place as an `IWeatherPlace` host. No Weather service reads an ambient current user. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddWeather()`. |
| `src/TayOs.Traffic` | Saved traffic cameras in the `traffic` schema, as plain owner-scoped records. Its owner link adds each opened user's store, Core's `ITrafficCameras` (`TayOs.Traffic`, `user.TrafficCameras`): at most 12 cameras per owner in the order they were added, each with its catalog provider's ID, the catalog's camera ID and the name at save time, publishing `ITrafficCameras.Changed`. Cameras are chosen from Core's `ITrafficCameraCatalog`, which a provider implements. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddTraffic()`. |
| `src/Providers/TayOs.Provider.Wsdot` | WSDOT's public highway camera RSS as the opt-in `ITrafficCameraCatalog`. The catalog is shared across owners, refreshed at most once every 24 hours through the public-destination SSRF policy, keeps its last good copy when a refresh fails, and lists only items whose snapshot is on `https://images.wsdot.wa.gov`. Item descriptions and update times are ignored. Also implements `ITrafficSnapshotReader` for saved cameras, with a shared snapshot cache served through the [cached image route](#module-primitives). Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddWsdot()`. |
| `src/Providers/TayOs.Provider.OpenMeteo` | Open-Meteo place search and forecasts, with the shared request budget. Implements Core's `IWeatherPlaceSearch` and a place link that binds `IForecastFeature` with Open-Meteo's credit to every place. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddOpenMeteo()`. |
| `src/Providers/TayOs.Provider.Noaa` | NWS alerts and NOAA/NWS MRMS radar. Place links bind `IRadarFeature` and `IAlertFeature` only to places inside NOAA/NWS coverage, checked without a network call. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddNoaa()`. Each weather provider applies the same outbound HTTP policy to its named clients, covered by `WeatherHttpPolicyTests`. |
| `src/TayOs.Jobs` | Durable job queue, worker, handlers, orchestration, scheduling, protected job data and the `jobs` schema. Only references Core, `TayOs.Plugins` and its own packages; registers through `builder.TayOs.AddJobs()`. |
| `src/TayOs.Core` | Shared dashboard contracts (`TayOs.Core.dll`): work-item requests and progress, calendar snapshots and the seven-day `CalendarAgenda`, shared conversation and digest records, and narrow interfaces such as `IAgentOrchestratorService`. Well-known mail and calendar job kinds and change topics live in their feature contract namespaces, and the contracts a module's providers implement live with them (such as the weather provider contracts in `TayOs.Weather`). Core must not reference EF Core, ASP.NET Core, provider SDKs or host configuration. |
| `src/TayOs.Data` | Provider-neutral EF Core contexts and stores, owner scopes, retention, startup migration orchestration, the Data Protection key repository and EF readiness check registration. Exports no public types. |
| `src/TayOs.Data.Postgres` | PostgreSQL operations (including atomic key inserts), model mappings, all production migrations and their design-time tooling, and the probe's PostgreSQL connection settings. The host selects it with `builder.TayOs.AddPostgres()`. |
| `src/Providers/TayOs.Provider.CalDav` | Read-only CalDAV calendars and to-do lists through a server credential account: principal and calendar-home discovery, `calendar-query` reads, and `sync-collection` or CTag change checks for event calendars. Binds `ICalendarReadFeature` and `ITaskReadFeature` for its own row according to the grant. Uses the provider SDK, BCL `System.Xml` for WebDAV multistatus and Ical.Net for iCalendar data. |
| `src/Providers/Shared/ICalendar` | Not a project: bounded iCalendar loading and Ical.Net recurrence and time-zone expansion, compiled into the ICS and CalDAV providers because providers can't reference each other. |
| `src/Providers/TayOs.Provider.Google` | Google OAuth registration data and Gmail, Calendar and Tasks features. Uses the provider SDK and the Gmail, Calendar and Tasks SDKs, not the web host. Named for its vendor because it serves several modules. |
| `src/Providers/TayOs.Provider.Microsoft` | Microsoft OAuth registration data and Outlook mail, calendar and Microsoft To Do features. Uses the provider SDK and Microsoft Graph, not the web host. |
| `src/Providers/TayOs.Provider.Rss` | The News module's RSS and OPML provider: feed features, parsing and the fetch state model. Uses the provider SDK, not the web host or the News module. Named for its source because it serves only News. |
| `src/TayOs.Plugins` | The provider and module SDK: `ITayOsBuilder` and provider registration, the [module primitives](#module-primitives) (jobs, account sync, feature and retention policies, `TayOs.Ai` structured replies), plus the EF extension points for plugins that own tables. See [database model plugins](#database-model-plugins). |
| `src/TayOs.Panes` | The Razor Class Library for all dashboard panes, with one folder per pane, shared composition and layout, and fakeable input contracts. The project may reference only Core and the .NET and ASP.NET Core shared frameworks. The web host registers the panes and supplies production inputs. |
| `src/TayOs.Panes/Workstreams` | The Queue pane (components, descriptor and scoped styles) in the `TayOs.Panes` Razor Class Library. It renders job progress and raises cancel and retry through the shared pane context; job execution and persistence stay in `TayOs.Jobs`. |
| `src/TayOs.Panes/CopilotSessions` | The Copilot sessions pane (components, descriptor, contracts and scoped styles) in the shared Razor Class Library. It lists the owner's journaled Copilot sessions with a status filter and shows each session's events, polling active sessions, through `ICopilotSessionsPaneSource`. Content is rendered as plain text only. The host adapter reads the user's `ICopilotSessionReader` (`user.CopilotSessions`). |
| `src/TayOs.Panes/AgentRuns` | The Agent runs pane opens to owner-scoped run history and results. Its navigation separates built-in agents, private definitions and cron schedules, preserving open drafts when switching between views. It reads and acts through the Core agent contracts (`IAgentRunHistory`, `IBuiltInAgents`, `IPrivateAgents`, `IAgentSchedules`), which `TayOs.Agents` implements. |
| `src/TayOs.Panes/Accounts` | The Accounts Settings section in the shared Razor Class Library. It uses `IAccountsPaneSource` for owner-scoped records and form destinations, and `ICalendarPaneSource` for the owner's calendar selection. The web host owns OAuth, provider configuration and the antiforgery-protected POST endpoints. |
| `src/TayOs.Panes/Mail` | The Mail pane (components, descriptor, Mail-only contracts and scoped styles) in the shared Razor Class Library. It opens on the **Inbox** tab, the whole saved Inbox newest first (`PaneInboxOverview.Inbox`) with synced folders and no triage status or actions; the **Analysis** tab (`/mail/analysis`) holds the triage folders, Briefing, Cleanup and the reading pane's analysis actions. Plain message links open in Inbox and `PaneDestination.MailAnalysisMessage` links open under `analysis/`. It reads and marks the saved Inbox through `IMailPaneInbox`, loads and changes the explicit mailbox selection through `IMailboxSelection`, and queues owner-scoped jobs through Core's `IAgentOrchestratorService`. Inbox queries, mailbox tools, provider sync and job execution stay in `TayOs.Mail`, behind Core interfaces. |
| `src/TayOs.Panes/News` | The News pane (component, descriptor and scoped styles), colocated in the `TayOs.Panes` Razor Class Library under the `TayOs.Components.Panes.News` namespace. It lists, adds, imports, edits and removes owner-scoped subscriptions and reads the saved digest through `INewsSubscriptionStore`, and queues the owner's feed refresh through Core's `IAgentOrchestratorService`. Feed validation and fetching (`PublicHttpFetcher` and its SSRF policy), article reading, the refresh job and its scheduler live in `TayOs.News`; the pane reads them through the Core contracts in `TayOs.Services.News`. The `TayOs.Panes` build check (Core and the ASP.NET Core shared framework only) applies. |
| `src/TayOs.Panes/Messages` | The Messages pane (component, descriptor and scoped styles), colocated in the `TayOs.Panes` Razor Class Library under the `TayOs.Components.Panes.Messages` namespace. It lists the owner's recent conversations (source, subject, participant and message counts, latest activity and Needs you) with each connection's last Inbox sync through `IMessagesPaneSource`; lists carry no message text. Selecting a conversation opens `/messages/threads/{threadKey}`, whose segment is the base64url-encoded opaque thread key, and reads the conversation with its saved messages, oldest first, through `ReadThreadAsync` rather than the loaded lists, so a bookmark, reload or Back/Forward reopens it. An unknown or another owner's key shows the same unavailable detail. Each saved body is rendered as plain text, and a missing, failed or unavailable body shows its labeled preview instead. The host adapter reads Core's `IMessageThreadSource` and the Inbox sync state; the pane generates no content and never reads a provider. The `TayOs.Panes` build check (Core and the ASP.NET Core shared framework only) applies. |
| `src/TayOs.Panes/Today` | The default pane. It shows job attention and recommendations even when mail and calendar are disabled. With calendar enabled, it reads the selected calendars through `ICalendarPaneSource` and builds the agenda with Core's `CalendarAgenda` and the device time zone. With mail enabled, it reads and marks Needs you mail through `ITodayPaneInbox`. Now / Next shows today's agenda with the current or next event and free block, links to Needs you and opens Calendar for later days, and Sources groups owner-scoped calendar and Inbox syncs away from the Paper and briefing refresh. The bulk sync only appears when there is more than one eligible source. Legacy `overview` destinations open Today. |
| `src/TayOs.Panes/Calendar` | A read-only week/day hour grid over `ICalendarPaneSource` (events placed by time, overlaps side by side, sized by `calendar.js` to fill the viewport), with on-demand sync through `IAgentOrchestratorService`. The drawer and Accounts edit the same calendar selection that Calendar, Today and agents use. The pane doesn't queue calendar changes; existing change jobs remain visible in Queue. |
| `src/TayOs.AppHost` | Aspire composition root: starts the web app, PostgreSQL, Redis and development Authelia, and passes resource references and connection settings to the host. |
| `src/TayOs.ServiceDefaults` | Shared health endpoints, service discovery registration, and privacy-filtered OpenTelemetry for `os-web`. |
| `tests/os-web.Tests` | Host composition (including tab order), sign-in and startup migrations, host-owned providers, durable job and pane-input wiring, and the [assembly layering](#assembly-layering) checks in `ProviderBoundaryTests`. See [its README](tests/os-web.Tests/README.md). |
| `tests/TayOs.Core.Tests` | Plain unit tests for `src/TayOs.Core` (contract rules, persisted enum and JSON shapes, dependency boundary). It references only Core, so it needs no Aspire, database or web host. |
| `tests/TayOs.AI.Tests` | `TayOs.AI` tests: the Copilot SDK adapter, chat and embedding clients, and session journaling and export, with fakes for the SDK. Database cases use `[PostgresFact]`. |
| `tests/TayOs.Data.Tests` | Database-free persistence unit tests. No Aspire, web host or container runtime. |
| `tests/TayOs.Provider.Google.Tests` | Google configuration and Gmail, Calendar and Tasks adapter tests using fake HTTP responses. No real accounts or host. |
| `tests/TayOs.Provider.Microsoft.Tests` | Microsoft configuration and Outlook mail, calendar and To Do adapter tests using fake HTTP responses. No real accounts or host. |
| `tests/TayOs.Agents.Tests` | Agent runs module tests: admission, replay and lease recovery, deadlines, read tools, cards, the built-in catalog, private agents, cron schedules and run history. Compiles the module's source so it can test internal types without friend access. Database cases use `[PostgresFact]`. |
| `tests/TayOs.News.Tests` | News module tests: fetching and the SSRF policy, robots handling, refresh, OPML, subscriptions, publishers, the digest agent and the news stores, plus the News pane against the module's real inputs. Compiles the module's source so it can test internal types without friend access. Database cases use `[PostgresFact]`. |
| `tests/TayOs.Today.Tests` | Today module tests: the saved-source edition with modules left out, curation validation and dispatch through a recording `IChatClient`, and the daily schedule. Compiles the module's source so it can test internal types without friend access. Scheduler cases use `[PostgresFact]`. |
| `tests/TayOs.Traffic.Tests` | WSDOT catalog and snapshot tests through `AddWsdot()` with a fixture RSS feed, fake HTTP responses and `FakeTimeProvider`: parsing and the image-host allowlist, name search and its result limit, the opt-in check, the shared 24-hour cache and keeping the last good copy; snapshot reads only for saved, listed cameras, rejected responses and destinations, the 60-second reuse, revalidation and stricter `Cache-Control`. No host, database or network requests. Saved-camera tests run with the PostgreSQL suite. |
| `tests/TayOs.Weather.Tests` | Weather provider tests through `AddOpenMeteo()` and `AddNoaa()` with fake HTTP responses and `FakeTimeProvider`, reading features from places built by their links; coverage-based binding, an override link and the user's place entries; each provider's HTTP client policy; and `user.DailyWeather` through `AddWeather()` with fake places and a fake forecast link. Tests open users through the registered user links (`WeatherTestUser`) rather than binding a current user. No host, database or network requests. Saved-place tests run with the PostgreSQL suite. |
| `tests/TayOs.Provider.CalDav.Tests` | Database-free CalDAV tests against a fake server with synthetic multistatus responses. |
| `tests/TayOs.Provider.Rss.Tests` | Database-free RSS, Atom and OPML parsing tests. |
| `tests/TayOs.Panes.Tests` | Database-free tests for shared pane composition, layout, identity and namespace boundaries, plus bUnit tests in one folder per pane. The namespace boundary test scans the `TayOs.Panes` assembly (signatures, attributes and resolved IL, including generated Razor code) and reports the source and target types when one concrete pane namespace uses another. The root `TayOs.Components.Panes` namespace and other non-pane namespaces such as `Layout` are shared. |
| `tests/TayOs.Panes.Tests/Workstreams` | bUnit tests that render Queue from synthetic job states and fake cancel and retry callbacks. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Tests/CopilotSessions` | bUnit tests for the session list order and filter, event rendering as plain text, live updates with `FakeTimeProvider`, paging, not-found, loading, empty and error states using fake pane inputs. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Tests/Accounts` | bUnit tests for connected and disconnected states, account actions, calendar selection, and antiforgery form fields using fake pane inputs. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Tests/Mail` | bUnit tests for Inbox groups and filters, mark handled, mailbox selection and job queueing using fake pane inputs. No Aspire, database, credentials or mailbox account. |
| `tests/TayOs.Panes.Tests/News` | bUnit tests for subscriptions and the digest, feed refresh, adding feeds, OPML preview and import, following OPML lists, edit conflicts and removal using fake pane inputs. No Aspire, database, network requests or credentials. |
| `tests/TayOs.Panes.Tests/Messages` | bUnit tests for the thread list and its order, sync freshness, and the no-account, reconnect-needed, no-recent-conversations and load-failure states using fake pane inputs and `FakeTimeProvider`. No Aspire, database, credentials or mailbox account. |
| `tests/TayOs.Panes.Tests/Today` | bUnit tests for source switches, agenda, selected calendars, Needs you, refresh queueing and freshness, and live job attention, retry and recommendations. No Aspire, database, Outlook or mailbox account, or network requests. |
| `tests/TayOs.Panes.Tests/Calendar` | bUnit tests over fake saved calendars for read-only event display of selected calendars, the legend, navigation and refresh. No Aspire, database or credentials. |
| `tests/TayOs.Data.IntegrationTests` | PostgreSQL tests for migrations, owner isolation, persistence and queue leases. |
| `tests/TayOs.Testing.Plugin` | Test-only plugin built against Core and `TayOs.Plugins`, as a module would be: a job, agent tools and an owned table. Host and integration tests use it to exercise the plugin APIs. |
| `tests/TayOs.Testing.Postgres` | PostgreSQL migrations and design-time factory for the test plugin, kept separate from its EF-only model. |
| `tests/TayOs.Testing.AppHost` | Test-only support library. Both integration suites use its Aspire fixture, which starts only the production AppHost's PostgreSQL resource and creates a database per test. |
| `deploy/` | Self-hosting stack: Docker Compose, Caddy, Authelia and `init-secrets.sh`, plus the operator guide `OPERATIONS.md`. |
| `.github/extensions/delivery-board` | Copilot Delivery board canvas, orchestration tools and colocated tests. Separate from the dashboard. |
| `.github/workflows` | CI for .NET, the Delivery board extension and the container image. |

The Mail pane browses watched folders through `IMailFolderBrowsing`. Unread counts and sender/subject
search come from the local copy. Opening a message reads it without marking it read, converts HTML to
plain text, and falls back to the saved preview when the full body is unavailable. Folder browsing
does not run Inbox triage or offer cleanup actions.

## Architecture decisions

| Decision | Why |
|---|---|
| Compose registered pane descriptors in the Blazor host. | `Home.razor` gives `PaneViewManager` a `PaneViewContext` with live job state and callbacks. The manager turns descriptors into tabs for `DashboardShell`. Panes use narrow inputs instead of reaching into the host or another pane, so they can render with fakes. |
| Put long-running work behind `IAgentOrchestratorService` and a PostgreSQL queue. | Jobs, progress, and outcomes outlive a Blazor circuit. The worker owns execution and retries; the pane submits work and renders its status. |
| Bind the user at the request, circuit or job boundary. | Normal stores and topic subscribers take their owner from the scope or an opened user, not from an ID supplied by UI code or a job payload. Cross-owner operations use owner-agnostic system services that take owner IDs explicitly. |
| Bind provider capabilities to each connected account. | A provider can support a feature that a particular grant doesn't allow. Callers ask for the typed feature instead of branching on Outlook versus Gmail. |
| Invalidate saved data by owner and topic. | Panes reread only their inputs when data changes; PostgreSQL records, not process-local notifications, are the source of truth. |
| Keep runtime wiring in Aspire and provider SDKs behind provider features. | Libraries can be tested without running the stack. Hosted environments supply the same web-host configuration without depending on local development resources. |

### Assembly layering

Every project under `src/` has one layer, listed in [`Directory.Build.targets`](Directory.Build.targets):

| Layer | Projects | May reference |
|---|---|---|
| Host | `os-web` | Anything below. It's the only production consumer of modules and providers, and the only direct project reference to `TayOs.Data.Postgres`. |
| Platform services | `TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`, `TayOs.Data.Postgres` | Core, `TayOs.Plugins`, their allowlisted packages and the .NET and ASP.NET Core shared frameworks. The PostgreSQL provider also references `TayOs.Data`. |
| Modules | `TayOs.Mail`, `TayOs.Calendar`, `TayOs.News`, `TayOs.Agents`, `TayOs.Tasks`, `TayOs.Weather`, `TayOs.Traffic`, `TayOs.Today` | Core, `TayOs.Plugins`, their allowlisted packages and the .NET shared framework. |
| Providers | `TayOs.Provider.CalDav`, `TayOs.Provider.Google`, `TayOs.Provider.Ics`, `TayOs.Provider.Microsoft`, `TayOs.Provider.Rss`, `TayOs.Provider.OpenMeteo`, `TayOs.Provider.Noaa`, `TayOs.Provider.Wsdot` | The same as modules. |
| Shared | `TayOs.Core`, `TayOs.Plugins`, `TayOs.Panes`, `TayOs.ServiceDefaults`, `TayOs.AppHost` | What their own project checks allow. None references the layers above. |

A module never references another module or a provider, and a provider never references its module:
a module's provider contracts live in Core with the module's other contracts, as the weather place
features (`IForecastFeature`, `IRadarFeature` and `IAlertFeature`) do. Modules and providers don't declare `InternalsVisibleTo`, including to tests. Each assembly's public
surface is its `ITayOsBuilder` extension class, its options and reviewed read APIs; everything else is internal.

Account providers supply Mail's thread source and cleanup destinations through `AccountProviderMetadata` at registration.
Read this metadata by the saved provider key so cached threads and historical plans can still render without tokens,
even when OAuth credentials are missing or invalid.
Metadata is not a write capability; the connected account's move feature and the grant and approval checks still gate every write.
Keep existing destination IDs stable because saved previews and their approval digests include them.

The host declares no feature code: no job handlers, schedulers, stores, entities, model plugins or
providers. `os-web/Services` holds only host concerns: sign-in, OAuth (including connected-account
resolution and delegated tokens), the current user, owner sessions, the shared cache, outbound HTTP
policy, origins and composition. Each `Components/Panes/<Pane>` folder
holds only `<Pane>PaneInputs.cs`: host registration, a user feature link, and internal sealed adapters
that implement only the pane's input contracts from `TayOs.Panes`. Pane links bind adapters after
`await next()` so they see the opened user's decorated features. Panes read the adapters from
the user cascaded by `TayOsUserBoundary`. Anything else, such as redaction or workflow logic,
belongs in the module or platform service whose read API the adapter calls.

The build enforces the references: an unlisted project, a reference to a platform service, module or
provider from anything but the host, a reference outside Core and `TayOs.Plugins`, a package outside
the project's allowlist, a direct assembly or framework reference, or friend access from a module or
provider fails the build. `TayOs.Data.Postgres` may reference `TayOs.Data`; no other production
implementation may reference another implementation. `Npgsql*` and `Pgvector*` package references
are forbidden in production projects other than `TayOs.Data.Postgres`, even if someone adds them to a layer allowlist.
`ProviderBoundaryTests` in `tests/os-web.Tests` checks the rest: each
assembly's exported types against its reviewed list, the host's types and folders, and the files in
`os-web/Services`. Change those lists only after review.

#### Adding a feature or plugin

Every new feature or plugin starts as its own `TayOs.<Area>` module, with any sources it reads in
`TayOs.Provider.<Source>` providers, and one `Add<Area>()` call on `ITayOsBuilder`. Add the project to
its layer and package allowlist in `Directory.Build.targets` and its entry point to `ProviderBoundaryTests`.
The host only adds a pane input adapter in `Components/Panes/<Pane>/<Pane>PaneInputs.cs` and the
registration call in `Program.cs`. See [adding a module](#adding-a-module) and
[adding a provider assembly](#adding-a-provider-assembly).

Modules are named `TayOs.<Area>` and providers `TayOs.Provider.<Name>`, in `src/Providers/`:

- A module is `TayOs.<Area>`, such as `TayOs.Mail` or `TayOs.Weather`.
- A provider that serves only one module is named for its source:
  `TayOs.Provider.<Source>`, such as `TayOs.Provider.Rss` or `TayOs.Provider.OpenMeteo`.
- A provider that serves several modules through a connected account is named for its vendor:
  `TayOs.Provider.<Vendor>`, such as `TayOs.Provider.Microsoft` (Outlook mail and calendar) or `TayOs.Provider.Google`.

#### Module and provider ownership

Owners contribute their behavior; shared code doesn't name modules or providers. Shared code is the
platform services (`TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`), `TayOs.Plugins`, Core's shared models, the
host, and the modules that combine other modules' output (`TayOs.Agents`, `TayOs.Today`). The project
references already keep it from calling a module; this rule keeps it from knowing about one.

When shared code needs module- or vendor-specific behavior, add an extension point to `TayOs.Plugins`,
such as a registration option, a keyed service or a contributor interface, and have the owner register its
behavior in its own `Add<Area>()`. Module data travels in named result sections and typed payloads, not in
new properties on shared types. Vendor knowledge stays in the vendor's provider, behind account features.
Adding or removing a module or provider then changes only that project and its `Add<Area>()` call.

Warning signs in shared code:

- A `switch`, `if` chain or list that names specific modules, providers, vendors, job kinds, tool IDs or pane IDs.
- Decoding another module's results or payloads, or a property on a shared type that only one module fills.
- Another area's labels, help text or prompt wording.
- Provider IDs such as `"graph"` or `"google"` outside their providers.

Good examples:

- Account features: Google's account link binds Gmail's implementations of the Mail
  feature contracts, so Mail asks the connected account for `IInboxChangesFeature` without knowing the
  vendor. See [connected accounts and features](#connected-accounts-and-features).
- Retention: `DatabaseRetention` prunes the platform's data, then runs every registered `IRetentionPolicy`.
  Mail registers its own policy instead of Data deleting Mail rows.
- Today controls: each pane descriptor returns its own `IPaneView.TodayControls`, and Today composes them
  without referencing other panes.
- Agent tools: a module calls `AddAgentTool` in its `Add<Area>()` and Agents discovers the keyed
  `AgentToolRegistration`. See [agent tools](#agent-tools).

`ProviderBoundaryTests.SharedCodeDoesNotNameModulesOrVendors` enforces the rule as a ratchet. It reads
signatures and resolved IL in `TayOs.Jobs`, `TayOs.AI`, `TayOs.Data`, `TayOs.Plugins`,
the host's `TayOs.Services` types, `TayOs.Agents` and
`TayOs.Today`. It reports each use of another module's Core namespaces and types, each inlined copy of a
module's Core constant, and the literals `"graph"` and `"google"`, with the source type and member and the
target. The module areas are listed in `ModuleAreas`.

Today's violations are listed in `KnownOwnershipViolations`, one `#<issue> <source type> -> <target type, constant or literal>`
line each, grouped by the sub-issue of [#502](https://github.com/twsouthwick/taylor-os/issues/502) that removes them. The PR that delivers each of those issues
removes its own lines: the test fails when a listed violation no longer occurs, as well as on a new one.
Don't add lines for new code; add the extension point instead. A narrow Core contract that a scanned project
genuinely shares, such as Today reading `IDailyWeather`, goes in `SharedModuleContracts` with its reason,
and only after review.

### Application workflows

`os-web` composes the platform services (`TayOs.Data`, `TayOs.Data.Postgres`, `TayOs.Jobs`, `TayOs.AI`), `TayOs.Panes`, the providers and the modules (`TayOs.Mail`, `TayOs.Calendar`, `TayOs.News`, `TayOs.Tasks`, `TayOs.Weather`, `TayOs.Traffic`, `TayOs.Today`, `TayOs.Agents`).
Implementations point inward to `TayOs.Core` and `TayOs.Plugins`, with the PostgreSQL provider also pointing to `TayOs.Data`.
The Aspire AppHost owns runtime resources and supplies their configuration to `os-web`.

Under `os-web/Services`, keep sign-in, owner/session and OAuth checks and the other host concerns
listed in [assembly layering](#assembly-layering). Keep provider API code behind the account features. Keep the
platform's stores, queue leases, retention and encrypted persistence in Data, and each module's use cases,
prompts, stores and jobs in the module. For example, the Messages digest job in `TayOs.Mail` reads
the current user's threads, asks the tool-free `IChatClient` registered by `TayOs.AI`, validates the reply and saves
the digest under the job's lease. Only shared contracts cross layers.

Modules and host features use AI only through `Microsoft.Extensions.AI`'s `IChatClient` and
`IEmbeddingGenerator<string, Embedding<float>>`, and wrap a structured call in `AiJobReplies.RunAsync`
from `TayOs.Plugins` so failures map to job states as before. `TayOs.AI` keeps `IAgentFactory`
internal: it's the Copilot SDK seam that `CopilotChatClient` and the session journal decorate, not a
consumer contract. Agent runs pass their per-run tools, instructions, response schema and the pre-dispatch
recheck through `ChatOptions`.

`TayOs.AI`'s owner link creates each user's Copilot chat client and Copilot session journal. Read the client
from the user's `IChatClient` feature and the journal with `user.CopilotSessions`, whose contracts live in Core.
The client closes with the user. Until each module takes its user, the shared `IChatClient` and
`ICopilotSessionReader` registrations forward to the scope's user; they bind no owner themselves, and the
embedding generator stays owner-agnostic.

### Service registration

[`Program.cs`](src/os-web/Program.cs) only composes the host: `AddServiceDefaults()`,
`AddDashboard()`, `AddConnectedAccounts()`, `builder.TayOs.AddPlatform().AddPostgres()`, the providers, then
the modules (`AddNews().AddCalendar().AddMail().AddWeather().AddToday().AddAgents()`), followed by `UseDashboard()` and `MapDashboard()`. Each `Add…` lives with the class
it registers, as a C# extension block in that class's file:

- Extend the narrowest builder the registration needs: `IServiceCollection` when it only adds
  services, `IHostApplicationBuilder` or `WebApplicationBuilder` when it reads configuration or
  the environment, and `ITayOsBuilder` for features that use the plugin APIs. Middleware and
  endpoints use `IApplicationBuilder`, `IEndpointRouteBuilder` or `WebApplication`.
- Use a separate `<Area>Registration.cs` only when the registration spans several classes and none
  of them owns it, as `DashboardRegistration` and `PlatformRegistration` do.
- Register dependencies with `TryAdd…` and `TryAddEnumerable`, so an `Add…` can be called in any
  order or more than once. If it calls framework methods that aren't safe to repeat, return early
  when its own registration is already present. `HostRegistrationTests` checks the composites.
- Bind and validate options in the area's `Add…`, and log startup notices from the component,
  not from `Program.cs`. An `Add…` returns its builder, never a value for the caller to act on.
- Don't add registrations, options binding or log calls to `Program.cs`.

When a registration depends on what plugins add, use the `ITayOsBuilder` hooks that run for
items added both before and after the call. `AddConnectedAccounts()` uses
`ConfigureAccountProviders()` and `ConfigureProviderHttpClients()` to enable each provider's OAuth
scheme and HTTP policy, so the providers can be registered in any order. It reads the account
settings (`TAYOS_CONNECTED_ACCOUNTS_ORIGIN`, `GRAPH_*`, `GOOGLE_*`) from the host configuration, once
per key, so the OAuth schemes and the Accounts section always agree. Tests supply them with in-memory
configuration rather than environment variables. The database migrator
inserts itself ahead of every hosted service, wherever it's registered.

### Durable jobs

Panes submit a `TabWorkRequest` and render `WorkItemProgress`. `TayOs.Jobs` registers its owner link,
the job state and log stores and `JobWorker` through `builder.TayOs.AddJobs()`. The owner link creates each
user's `JobQueue` and `AgentOrchestrator`, which use the user's ID and `user.Data` for enqueue, reads,
cancellation and retry. Read the work items with `user.Jobs` (Core), and the owner's latest jobs and job
logs with `user.JobStates` and `user.JobLogs` (`TayOs.Plugins`). Until each module and the host take
their user, the shared `IAgentOrchestratorService`, `IJobStateStore` and `IJobLogReader` registrations
forward to the scope's user when called; the rest of `IJobStateStore` works on the caller's context and
binds no owner. Claims, leases and `AccountSyncScheduler`'s due-account listing are owner-agnostic and take
owner IDs explicitly; the scheduler then opens each owner's user to queue its jobs. `JobWorker`
claims work in a system scope, then opens the claimed owner's user around the handler and disposes
it afterwards. Handlers implement `IJobHandler<TPayload>.RunAsync(payload, JobContext
context, ct)`. `context.User` is that opened `ITayOsUser`, not an identity from the
payload, so `context.User.Accounts`, `context.User.Feeds` and the other user features read only
the job owner's data. `context.Job` has the job's ID, execution ID, kind, attempt, connection
alias and lease. `context.Connection` resolves the job's connected account from its alias in the
user's scope with `GetAsync` or `ResolveAsync`. It is null for kinds registered with
`JobConnection.None`, and its account is null when the connection is missing or its provider is
unavailable; the handler maps that to its reconnect or failure outcome. Don't inject
`ITayOsUser` into a handler, or check the owner yourself: the worker resolves
the handler from the scope of the user it opened for the job's owner, and a host that calls
`AddJobs()` without registering the user features fails at startup. `TayOs.Jobs` models the `jobs`
schema using EF Core; `TayOs.Data.Postgres` owns its PostgreSQL migrations. The worker keeps
lease maintenance separate, and progress checkpoints and results are fenced by the lease so an
expired attempt cannot overwrite a newer one. The SDK context's `IJobDatabaseOperations` uses the
caller's connection and transaction. `TayOs.Data.Postgres` implements it with PostgreSQL's database clock,
capacity lock, `SKIP LOCKED` and conditional lease updates. For owner-scoped read-modify-write,
`IOwnedRowLockStore` locks and returns a tracked row in the caller's transaction, including any
mapped concurrency token such as PostgreSQL's `xmin`.

To add a job:

1. Name its `JobKind` next to the feature, as `MailJobKinds`, `CalendarJobKinds` and
   `NewsJobKinds` do. A kind is an open, case-sensitive name of at most 32 ASCII letters, digits,
   `.`, `-` or `_`, stored as text, so a module needs no Core or schema change for a new kind.
   Reuse the public `DashboardJobPayload` if it carries the inputs you need. Otherwise pass
   `createPayload` to validate and build your own typed payload from the request on the server;
   only the value it returns is saved. For typed pane input, put it in `TabWorkRequest.Input` and
   declare its `requestInputType` on the registration. For a changed saved shape, pass a
   module-owned `readPayload` fallback. Progress shows the payload's `Source` and `Title`, or the kind's name, unless
   the registration sets fixed `labels`.
2. Register it with `AddJob<TPayload, THandler>(kind, ...)` on `ITayOsBuilder` or
   `IServiceCollection`, in the feature's `Add…`. The registration also tells the queue how to
   admit the kind: its `lane` (null runs on the job's connection), its `coalescing` (which active
   job a new request is acknowledged as), its `idempotencyKey` (null uses the request ID) and its
   `connection` (`Required`; `None` for owner-wide jobs that must not name one, with an optional
   `connectionNotUsedMessage`; or `Optional`). Mark it replay-safe only if it's safe to resume or
   retry, and keep approval and grant rechecks at the point of an external write.
3. Declare the rest of the kind's policy on the same call. The Copilot sessions an attempt runs are
   recorded for the owner unless the kind passes `recordCopilotSessions: false`, as automatic Inbox
   triage does because its consent promises that prompts aren't saved. Pass `progress` to
   add the kind's own `WorkItemProgress` fields from its payload and result, as Calendar's preview
   and apply jobs do. `TayOs.Jobs` doesn't name module kinds.
4. The queue checks that a named connection belongs to the owner. Kinds with extra request rules
   register an `IJobAdmissionPolicy`. A module that schedules its own requests sets
   `TabWorkRequest.ScheduledDueBeforeUtc` to the slot's due time, as the News refresh scheduler does.
5. Save module output with `JobResult.WithSection` under a stable module-owned name. Read it with
   `GetSection` in the owning module, including any fallback for older saved results. Other modules
   and panes use the owner's read API rather than decoding the result themselves.

See [dashboard jobs](src/os-web/Data/README.md#dashboard-jobs) for the queue contract and
[Copilot job handlers](src/os-web/Data/README.md#copilot-job-handlers) for the SDK adapter.

### On-demand agent runs

Agent runs live in `TayOs.Agents`, registered with `builder.TayOs.AddAgents()`. The dashboard reaches them only through the
Core contracts in `TayOs.Services.Agents`; a module's entry point starts its agent workflow through
`IAgentWorkflowEntryPoints` (the News digest's host adapter does). Mail, Calendar and News register their own read tools and
scope providers. The runner checks the selected source through its provider; Mail and Calendar fence against the host's
`IConnectedAccountRevisions`, Calendar also checks the inclusion revision, and News checks the public feed's access revision.
Without one of those modules, its optional tools appear unavailable and runs can start with the other sources.

The module's scoped `AgentRunService.StartAsync` accepts an explicitly authorized start with a caller-stable
request ID, definition revision, instructions and typed tool targets. Each start is limited to the sources
selected for it; there is no separate owner opt-in.
Manual starts, scheduler slots and other entry points use this same path; it does not itself schedule work
or discover definitions. A replay that passes admission returns the first run without replacing its configuration.
When an owner approves a schedule, capture `AgentRunService.AuthorizeAsync` with its selected sources and
save that approval with the schedule. Cron starts must supply it; never recapture it when a slot fires.

The job row is the run record. Its protected input holds the immutable snapshot; the dispatch
payload has only its reference. Automatic retries and lease recovery use that same row and snapshot.
An explicit retry of a terminal job creates a new job row with the original snapshot. The worker
publishes the final result only through its lease- and cancellation-checked finish.

The handler binds only selected tool IDs and their exact typed job targets in the claimed owner's scope.
Each selection binds one tool to one resource. Model arguments have no authority to choose an owner,
account, calendar or feed. Agent runs check the owner and current grants before dispatch, before
each tool retrieval and again before disclosing a result. Reconnecting an account, pausing a feed or excluding a calendar
invalidates prior approvals for that source even after access is restored.
No tool is implicitly available.

### Agent tools

Register a trusted plugin handler with `builder.AddAgentTool<THandler, TResource, TArguments, TResult>(
id, description, validateArguments, validateResult)` inside the module's `extension(ITayOsBuilder)` block.
The stable ID uses lowercase namespaced segments (`example.recent-items`); duplicate IDs are rejected.
The catalog exposes the description, resource type and JSON contracts for definition editors to present as
declarative choices. New typed handlers need no worker, Copilot factory or dashboard code. For an example
outside the web host, see [`TestAgentTools`](tests/TayOs.Testing.Plugin/TestAgentTools.cs).

Implement `IAgentToolHandler<TResource, TArguments, TResult>` and read only `context.Resource`, using
`context.User` for owner-bound features and stores. DI activates the handler with user-independent
dependencies. Agents provides `AgentOwnerResource` as an explicit scope, not a fallback for a
missing account, calendar or feed. Mail, Calendar and News provide `AgentAccountResource`, `AgentCalendarResource`
and `AgentFeedResource`, respectively. A scope provider supplies picker labels, missing-source guidance,
selectable options (including disabled options), attribution and the resource's current grant revision.
For another resource, derive a typed record from `AgentToolResource`. In the module's `IUserFeatureContext`
owner link, use `context.Host.SetAgentToolScope<TResource>(() => ...)` to supply the scope as a keyed
user feature. Its factory runs on first lookup and should use the user from the link, not DI. Set `IsNamed` for a scope
that accepts a key instead of listing options. Both picker values and entered keys for custom resources use the
existing `named` target format. Resolve only the exact host-selected value for that owner,
return null when denied and change the grant revision whenever authorization or the resolved resource identity changes.

A tool may supply a typed `readBriefing` callback to `AddAgentTool`. Share retrieval with the handler;
return bounded `AgentReadItem` excerpts and separate citation links. The runner checks the same binding before and
after retrieval and sends only excerpts to the model. Taylor OS renders the citation links.

Arguments are JSON objects with strict member binding; supply validation for values and result shape.
Don't accept target IDs or authorization in either contract. Return bounded excerpts, timestamps and references,
not raw bodies. These are trusted in-process **read-only** handlers, not a sandbox for uploaded code. Don't
register writes, shell, file access, arbitrary network or MCP, and don't log prompts, arguments or results.
The bundled `tayos.mail`, `tayos.news` and `tayos.calendar` tools only read the chosen saved Inbox, public feed
excerpts, or included calendar, respectively. Each returns at most ten items.

### Built-in agents

Register a shared definition in the plugin's `extension(ITayOsBuilder)` block with
`builder.AddBuiltInAgent(new("example.summary", "1", "Summary", "Summarize a saved source.",
"Summarize only the selected records.", [new("example.recent-items", Required: true)]))`.
The ID is namespaced, and `(ID, version)` must be unique. Definitions and tools may register in either order;
the host rejects unknown required tools at startup. Missing optional tools appear unavailable, and installed optional
tools are only available to a run if the owner selects a source.

Publish a new version when metadata, instructions or requirements change. A durable run stores its exact
definition version and selected sources in the encrypted job snapshot. The worker will not substitute
another version, and removing a version doesn't alter earlier results. Shared definitions aren't editable in
the dashboard.

In **Agent runs → My agents**, owners can create a private definition or copy a built-in's instructions,
tool requirements and selected sources into an editable draft. The picker uses the host's registered tools;
custom plugin scopes use an owner-authorized source key. An optional tool without a source isn't exposed
to the model. Instructions are plain text, and a saved source is a typed reference, not a credential or endpoint.
Copying preserves the declarative definition, not any built-in entry point or its implicit source selection.

Saving appends an encrypted, owner-scoped revision. Starts verify the current active revision under the
same owner lock as edits and archives, then queue an encrypted snapshot. Archiving blocks new starts
from every trigger, including cron and explicit retry, but leaves queued runs and history intact. The worker still checks
current grants for each run and read. Archiving also pauses the agent's schedules in the
same owner-locked transaction instead of leaving them active to retry rejected starts.

The **Agent runs** tab shows the status, timing, definition revision and trigger for each retained
run. Selecting a failed or cancelled run shows the latest retained success for the same definition
separately. Only successfully used, host-bound sources are attributed; labels and stable,
credential-free links come from the tool binding, never the model. Cancellation uses the job queue's
existing worker signal and finish fence. In-flight tool calls receive the run's cancellation token.
See [retention and deletion](src/os-web/Data/README.md#retention-and-deletion).

#### Pre-read mode

A built-in definition can set `Mode = BuiltInAgentMode.PreRead` in its object initializer. Before the model turn,
the run reads every selected source through its tool's briefing reader (the optional `readBriefing` argument of
`AddAgentTool`), behind the same owner, resource and grant checks as tool calls. The prompt holds one section per
tool, in definition order, labeled with the tool's display label: its scope provider's `ToolLabel`, else the
definition tool's `UnavailableLabel`, else its ID. The model gets the excerpts as untrusted data and no tools.
Taylor OS records a status for each section and the citation links from the briefing readers, independently of the
model response. An empty read is reported separately from an omitted source; revoked access stops the run instead of
silently replacing the selected source. When no section has records, the run returns "No records were available to
summarize." without calling the model. The host rejects a pre-read definition at startup when one of its installed
tools has no briefing reader, and pre-read runs ignore `CardOutput`.

`MinimumSources` sets how many sources a run must select, and `FeaturedOrder` lists the definition first in
**Agent runs → Built-in agents**, by ascending order. `Mode`, `MinimumSources` and `FeaturedOrder` aren't part of the
definition fingerprint, so adding them kept existing fingerprints; still publish a new version to change them.

Daily Briefing is a pre-read definition with a minimum of one source, featured first. It reads up to five saved
records each from the selected Inbox, public feed and included calendar, using the `tayos.mail`, `tayos.news` and
`tayos.calendar` briefing readers.

#### Card output

A definition can show its result as an [Adaptive Card](#adaptive-cards) instead of plain text. A built-in
definition opts in with `CardOutput = true` in an object initializer on its `BuiltInAgentDefinition`, which is
part of its version, so publish a new version to change it. A private definition opts in with **Show the result
as a card** in its draft, which saves a new revision. When a definition opts in, `AgentRunJobHandler` sends the
card schema as `AgentRequest.ResponseSchema`. It allows only the supported `TextBlock`, `FactSet` and one level
of `Container`, and requires a plain-text `fallbackText`. The worker validates the reply with
`CardParser.Parse` and saves the card JSON in the run result's optional `AgentRunCard` section, next to the
text. The run detail parses it again and shows it inside `CopilotOutput`. Sources and source statuses show as
they do for text results.

If the reply is malformed, oversized, uses HTML, actions or only unsupported elements, nests a `Container` in another
`Container`, has no visible text or facts, or needs card-level fallback, the run saves `fallbackText` (or the
cleaned raw reply) as its text. The run detail shows that text with a short notice that the card couldn't be
shown. The detail applies the same checks when it reads a saved card. A reply over four times the card size
limit isn't parsed; the run saves a bounded excerpt of it. Definitions that don't opt in, and runs saved before card output, have no card
section and show exactly as before. [Pre-read](#pre-read-mode) definitions such as Daily Briefing ignore card output
because they build their own prompt.

#### Scheduled runs

In **Agent runs → Schedules**, owners schedule a built-in agent (with its sources) or a private agent using
standard five-field cron (minute, hour, day of month, month, day of week) and an explicit time zone.
`CronSchedule` validates the expression and previews upcoming local times with their offsets. Lists, ranges,
steps and month and day names are supported; when both day fields are restricted a day matches either, as in
Vixie cron. A local time skipped when clocks move forward doesn't run, and a repeated local time runs once, at
its first instant.

A new or edited schedule is saved paused. Enabling it captures the current definition snapshot and
`AgentRunService.AuthorizeAsync` approval, encrypted with the `agents.agent_schedules` row. Every edit, pause,
enable, archive or failure changes the row's revision under the owner lock that queue admission also takes.

`AgentScheduleScheduler` lists due schedule IDs across owners every 30 seconds and calls
`AgentScheduleDispatcher` in each owner's scope. The dispatcher queues only the latest due tick, so missed
ticks after downtime coalesce into one run, through `AgentRunService` with the `Cron` trigger and a schedule
slot (schedule, revision, due instant). Admission rejects a slot for an earlier revision, a paused or removed
schedule, or a tick already handled, and skips a tick while the schedule's previous run is still queued or
running. The run and the schedule's next due tick commit in one transaction, so several schedulers, restarts
and replays queue each tick at most once. A rejected approval, source, definition or inference setting pauses
the schedule with an actionable error; the owner re-approves by enabling it again. Pausing, editing or removing
a schedule doesn't cancel runs it already started; cancel them in run history.

#### Moving an existing AI job to an agent run

Move an AI job when it needs owner-visible run history and can snapshot a versioned definition and
explicit authorization without changing what it reads or publishes. Keep deterministic feed refresh,
Inbox and calendar sync, and maintenance on the job infrastructure. Leave the Inbox triage trigger
on its existing event-driven path.

The News digest keeps its existing dashboard action, job kind, owner-wide queue lane and coalescing
key. The new action uses shared agent admission and a protected versioned snapshot. The News entry
point discloses its fixed, owner-scoped public-article policy; it doesn't expose other tools or let the
model choose sources. Recheck that policy and the operator setting before sending data and before
returning the result. Keep the existing structured result and publish only at the worker's fenced
finish so failures and cancellations cannot replace the last good digest. Do not infer schedule
consent from the existing action. For a cutover that reuses a job kind, document how workers hand off
legacy payloads and test both payloads against the same queue.

### Adding a module

A provider binds capabilities to a connected account and handles its external API and authentication.
A module uses those typed features regardless of which provider binds them. It owns the workflow:
jobs, settings, saved data, retention, and notifications. Adding or omitting a module does not
require a provider change, and a module never assumes that a provider is configured.

1. Create a `TayOs.<Area>` module project that references only Core and `TayOs.Plugins` plus its own
   allowlisted packages, and add it to `TayOsModuleProjects` with its package allowlist in
   `Directory.Build.targets` (see [assembly layering](#assembly-layering)). Expose a public `AddX()` extension on `ITayOsBuilder` and compose the module from
   internal registrations next to the classes they configure. The host calls `AddX()`; Core,
   Plugins, Data, Panes, providers and other modules must not reference the assembly. Do not
   grant friend access, including to tests. The standard dashboard composes every module;
   a dashboard host omitting one also excludes its dependent panes via `AddDashboard()`.
2. For persisted state, give the module its own schema, internal entities and
   [model plugin and migrations](#database-model-plugins). Keep settings out of platform
   entities. `DatabaseMigrator` applies the platform first, then the module's migrations;
   include the module's migrations context in the pending-model check. Keep generated migration
   classes internal.
3. Define job kinds and change topics with the feature's contracts, not in the platform
   catalogs. Register the module's jobs, account sync, feature policies and retention with the
   primitives below. Publish the owner's change topic only after saving data.
4. Expose narrow, owner-scoped read APIs. Put contracts panes consume in Core so Panes can
   use them without referencing the module. Keep stores, job handlers, entities and payload
   implementation details internal. Review any new public module type (options or read APIs)
   explicitly in `ProviderBoundaryTests`. Test through `AddX()` in a host with fake provider
   features and verify it also starts without a provider.
5. To contribute a Today card, implement Core's scoped `ITodayCardContributor` and register it
   with `builder.TayOs.AddTodayCardContributor<T>()`. Give it a stable, app-unique ID, a
   `TodayCardPlacement`, an order, the change topics that refresh it and plain-text fallback.
   Build a `Card` with `Card.Create()` in `GetCardAsync` and pass the fallback to `Build`; the
   host renders it with the shared `PaneCardControl`, without a module-specific pane or Razor
   component. The contributor runs in the signed-in user's scope and receives no caller-supplied
   owner ID. Register submit-action handlers with
   `builder.TayOs.AddCardActionHandler<T>()`; keep capability, grant and approval checks in the
   `ICardActionHandler`.
6. To contribute a section to The Today Paper, implement `ITodayPaperContributor` and register it
   with `builder.TayOs.AddTodayPaperContributor<T>()` from the owning module. Keep the section ID
   stable: saved editions use it to locate the lead without loading the module. Supply the section's
   order, notices and display stories separately from bounded model candidates. Recheck current
   source access before the model call and before saving. If a candidate supports enrichment, the
   owner authorizes the additional read; enriched text is never part of the model prompt. The masthead
   weather strip is a display-only exception through `IDailyWeather`, not a curation source.

### Module primitives

A module (such as `TayOs.Mail` or `TayOs.Calendar`) references only Core and `TayOs.Plugins` and
registers through `builder.TayOs.AddX()`. `TayOs.Plugins` gives it:

- **Jobs.** `AddJob<TPayload, THandler>` as above. A handler gets a `JobContext` with the
  owner's `User`, the job's details and lease in `Job`, its `Connection`, and `ReportAsync` for progress, and
  returns a `JobOutcome` with a `JobResult`. Module-specific results go in a named section with
  `JobResult.WithSection` and `GetSection`. Throw `TransientJobException`, `JobReconnectException`
  or `JobFailedException` for the outcomes the worker maps.
- **Transactional job admission.** A scoped `IJobAdmissionPolicy` checks a kind's request under
  the queue's owner lock. It can select the connection from a confirmed preview and initialize
  progress. Modules use `IJobStateStore` to check completed jobs and fence their writes on the
  active lease. A kind registered for write receipts may report an in-flight write's outcome
  after cancellation, but only while the original attempt holds the lease.
- **Account sync.** `AddAccountSync<TFeature>(kind, interval, source, title)` queues `kind` every
  `interval` (at least a minute) for each account, of every owner, whose bound features include
  `TFeature`. `AccountSyncScheduler` lists due connections in a system scope, binds each account
  in its owner's scope and queues one request per account and interval slot. It skips an account
  while a job of the kind is queued or running, when one was queued within the interval, and when
  the latest one asked for a reconnect, until the owner reconnects. Register the kind with
  `JobCoalescing.SameKindAndConnection` so a manual refresh and the scheduled one are the same job.
  The scheduler never depends on a provider: it reads only the bound features.
- **Change topics.** Define a module's topics next to its kinds, as `MailChangeTopics.Inbox(alias)`
  and `CalendarChangeTopics.Calendar(alias)` do, and publish with `IOwnerChangePublisher` only
  after the write commits.
- **Feature denials.** To deny an account feature from the module's own state, register an
  `IFeatureProvider<IAccountFeatureContext>` link at a positive order with
  `AddFeatureProvider<IAccountFeatureContext, T>(order)` and call `context.Deny<TFeature>()`. A denied
  feature isn't bound, so `Features.Get<T>()` returns null and `GetRequiredFeature<T>()` throws.
  `account.IsNotAllowed<T>()` tells a denial apart from a provider or grant that doesn't offer the
  feature, so a handler can say it isn't allowed rather than ask for a reconnect. Links are scoped and
  run in the account owner's scope.
- **Retention.** An `IRetentionPolicy` registered with `AddRetentionPolicy<T>()` prunes the
  module's expired rows each hour, after the platform's own retention, in a system scope. A
  transient failure is logged and retried on the next run.
- **Structured AI replies.** `TayOs.Ai.StructuredAiReply` parses and validates a model's JSON
  reply for application workflows.
- **Cached images.** A provider that shows fetched images registers an `ICachedImageReader` with
  `AddCachedImageReader<T>()`. The host maps each reader once at `<RoutePrefix>/{key}` (lowercase
  segments, unique per reader) for signed-in owners, with `nosniff`, `private, no-cache` and a sandboxed
  CSP, and serves only bytes whose `ImageSignature.Sniff` type matches. Reads never fetch: the provider
  fetches with `PublicDestinationPolicy`, `BoundedContent` and no redirects, then hands out unguessable
  keys. `TayOs.Provider.Wsdot` serves traffic camera snapshots this way.

Modules that own tables add an `IDbModelBuilderPlugin`, as described in
[database model plugins](#database-model-plugins).

### Collections and memory

Public and cross-assembly APIs use one rule for collections, so a caller can tell from the type
whether a result is a snapshot, single-pass or streamed:

| Callers need to… | Use |
|---|---|
| Enumerate once, synchronously | `IEnumerable<T>` |
| Enumerate and read the count | `IReadOnlyCollection<T>` |
| Index, revisit or rely on the order of a snapshot | `IReadOnlyList<T>` |
| Add to or remove from the caller's collection | `ICollection<T>` |
| Process items as a producer yields them | `IAsyncEnumerable<T>` |

- Arrays and `List<T>` are fine as internal storage and as the instance behind a read-only
  contract. Don't cast a returned read-only collection back to its concrete type to mutate it.
  Replace the snapshot on reload rather than mutating a list already handed to callers.
- Return `IAsyncEnumerable<T>` only when the producer can yield incrementally (a paged provider
  read or `AsAsyncEnumerable()` over a query) **and** the consumer doesn't buffer everything. When a
  caller needs a full snapshot anyway, such as `CalendarSync`'s atomic write, stream internally and
  return the list. Changing a return type alone isn't an improvement.
- Don't add `ToArray()` or `ToList()` to an already materialized result or to pass a sequence that
  is enumerated once.

Reduce allocations in this order:

1. **Don't buffer.** Read responses and files as streams under an explicit size cap. Keep paging
   in SQL with `Take`, project only the columns a read needs, use `AsNoTracking()` for read-only
   queries, and enumerate large reads with `AsAsyncEnumerable()` while building only the final
   result (as `NewsGroupedDigestStore` does).
2. **Don't copy.** Open a stream or decode text over the bytes you already hold. For
   `ReadOnlyMemory<byte>`, use `MemoryMarshal.TryGetArray` to wrap the exact segment and copy only
   when it isn't array-backed. Hash or measure serialized JSON by writing through a
   `Utf8JsonWriter` instead of materializing a byte array or string.
3. **Pool short-lived scratch storage only.** Rent from `ArrayPool<T>.Shared` and return in
   `finally`, as `PublicHttpFetcher` does. Pass `clearArray: true` when the buffer may have held
   private content: mail, tokens or provider payloads. Never pool data that is cached, returned to
   a caller or stored, and avoid scratch buffers over 85 KB, which land on the large object heap.
4. **Pool `StringBuilder` only on measured hot paths,** through an `ObjectPool<StringBuilder>`
   with a retained-capacity limit.

A memory change preserves behavior: size limits, validation failures, owner scoping,
transactions, retry and failure semantics, hashes and persisted shapes. Add a focused test where
one could regress.

## Dashboard panes

The shell remembers the browser's compact pane list preference. On narrow screens, one sticky bar
holds the active-pane picker and a compact job-status link. The dashboard H1 stays available to
assistive technology and receives navigation focus, while the pane supplies the visible content
heading. The pane that supplies the work queue sets `ShowsWorkQueue` on its descriptor to make
the shell's job status a link.
For transient action feedback, inject the circuit-scoped
`PaneNotifications` service and call `ShowAsync` with a `PaneNotification`. A notification can
include one `NotificationAction` targeting a `PaneDestination`. Toasts are docked below the
workspace scrollport so they don't cover pane controls. Keep loading, empty and persistent
error states in the pane rather than publishing them as toasts.

1. Put the controller, descriptor, and any pane-specific renderers, styles or input contracts in `src/TayOs.Panes/<Pane>/` under `TayOs.Components.Panes.<Pane>`. Inherit `ControlPane` for the controller and `ControlPaneView<YourController>, IPaneView` for the descriptor with its stable ID, title and icon. Put inputs used by multiple panes in the shared `TayOs.Components.Panes` namespace, like [`ICalendarPaneSource`](src/TayOs.Panes/ICalendarPaneSource.cs), rather than referencing another pane's namespace. Pane styles use the [design and palette tokens](#dashboard-themes) only: no literal radii, shadows, font stacks, control heights or focus and hover treatments.
2. Register `.AddPaneView<YourPaneView>()` in `AddPaneViews` in host [`PaneViewExtensions.cs`](src/os-web/Components/Panes/PaneViewExtensions.cs). Registration order controls navigation order within each group. Descriptors in `PaneGroup.Manage` appear below the divider in dashboard navigation. Descriptors with the same `TabGroup` within a pane group share one navigation entry and an in-pane switcher. If the pane needs services or feature gating, put both in `Add<Pane>PaneInputs()` in `src/os-web/Components/Panes/<Pane>/<Pane>PaneInputs.cs` and register the descriptor from there. The host composes panes after module registration. Descriptors supply metadata and typed `Content`, implemented by `ControlPaneView<TPane>`; they don't register services. Use current-user inputs, queue jobs through Core's `IAgentOrchestratorService`, and register host-owned handlers and hosted services in `os-web`.
3. Add bUnit tests with fake inputs in `tests/TayOs.Panes.Tests/<Pane>/`. Add the new namespace segment to the `Panes` set and the descriptor/component pair to the colocation theory in [`PaneNamespaceBoundaryTests`](tests/TayOs.Panes.Tests/PaneNamespaceBoundaryTests.cs). Update the host's [`PaneViewRegistrationTests`](tests/os-web.Tests/PaneViewRegistrationTests.cs) for the new tab and its position. No route, `Home.razor`, project, solution, or container changes are needed just to add a pane.

### Settings and visibility

Register a Settings section with `AddSettingsSection<TSection>()` from the owning
`Add<Pane>PaneInputs()` extension. Derive its descriptor from `SettingsSectionView<TControl>`
and its controller from `ControlPane`, just like a reader. `/settings` lists sections in
registration order using each section's icon, title and optional `Summary`. The index stays
beside the section on desktop; at widths up to 56rem or on a coarse pointer, the section shows
a back link instead. Section controls still render in `PaneControlShell`. Each section has a
`/settings/{section}` route; `DetailRoutes` are relative to that route and bind detail IDs to
`PaneDestination.ItemId`. Use `SettingsPaneView.Destination` with `PaneRoutes.Href` or
`PaneNavigation.Navigate` to link to a section or detail.

A section that belongs to a provider goal sets `ProviderGroup` to that `IProviderGroup.Id`, in the
owning pane's own section class (Weather places uses Weather, News sources uses News, and Traffic
cameras uses Traffic). While that group and the Providers section are registered, the section leaves
the index and appears as a link row (icon, title and summary) in the group's card on Providers, even
when all of the group's providers are off; a group with nested sections but no providers still shows its card.
The nested page's phone back link reads "‹ Providers" and points at the group's card
(`SettingsPaneView.ProviderGroupHref`), the desktop index marks Providers as current, and a
breadcrumb reads Settings › Providers › *section*. A section whose group isn't registered stays
top-level. Nesting only changes placement: the section keeps its `/settings/{section}` route.

`IPaneView.Visibility` defaults to `PaneVisibility.Always`. For a source-dependent reader, declare
`PaneVisibility.WhenUserHas<T>()` or `WhenUserHas<THost, TFeature>()` and supply the existing
owner-scoped refresh accessor when the entries can be invalidated or load lazily. The requirement
checks feature presence, not results from a provider or counts from a pane's read model. The dashboard
rechecks on `ITayOsUser.ChangeToken` and leaves unreadable panes visible. A user link can call
`IUserFeatureContext.Watch(topic)` for the owner topic that invalidates its entries.

Today is selected at `/` only when a registered `ITodaySourceRequirement` confirms a useful source.
If none does, including when a read fails, `/` opens the pane that declares `IPaneView.IsSetupLanding`
(Get started). It stays there when the first source appears and offers an explicit Go to Today link.
Global links back to the dashboard use the root path rather than a specific pane URL. The dashboard
doesn't render the active pane until the owner's first visibility read finishes.

A destination without a natural source feature gets a marker from its owning module. Derive a
`UserPresenceLink<TMarker>` (`TayOs.Plugins`) that names the owner topics and an owner-scoped
`HasAsync` query, and register it with `AddUserPresence<TMarker, TLink>()` from the module's `Add<Area>()`.
Binding only watches the topics; the marker is read on the first `user.ReadPresenceAsync<TMarker>(ct)`
and again after a topic changes, and a failed read keeps the previous marker. Queue uses `OwnerJobs`
(Jobs), Copilot sessions `OwnerCopilotSessions` (AI), and Agent runs `OwnerAgentWork` (Agents) or
any configured Settings section, so an owner with sources can start a first agent.

At a hidden pane's route, the shell shows a labeled unavailable state. It links to the pane's
`IPaneView.SetupDestination`, or to Get started when the pane has none, and back to the default pane
only while that pane is visible.

A section's `ConfiguredWhen` uses the same `UserFeatureRequirement` type and `SetupActions`
contributes the commands shown on Today. An unreadable requirement is not evidence that an
owner has no sources. Use `UserFeatureRequirement.Never` for sections that don't configure a source.

To contribute to Get started, implement `IOnboardingSource` on the owning Settings section. Return
the existing setup and recovery destinations, any per-owner provider opt-ins needed to use them,
and a count from saved state. Provider metadata can advertise setup capabilities without opening
a connection. The landing owns the presentation and does not fetch content or grant account access.

### Registering controls

- Override `DescribeControls()` on the controller. Return application-authored `PaneControl` records with pane-unique, stable IDs, a `PaneRegion`, and typed data. `DashboardShell` mounts the registered controller for either a dashboard tab or a Settings view; `PaneControlShell` renders its definitions without feature-specific branches or a whole-pane `RenderFragment`. Within each region it uses `Order`, breaking ties by declaration order. Use `Visible` to omit a control. Stable IDs preserve mounted control state on data refresh; changing owner remounts the pane.
- Use `PaneTextControl` for text and live status, `PaneStateControl` for loading, empty, notice and error states, `PaneButtonControl` for commands and `PaneListControl` for card lists with status and actions. For behavior those don't cover, use `PaneControl.For<YourRenderer, YourModel>(id, region, model)` and inherit `PaneControlComponent<YourModel>`. Keep that renderer scoped to one control, not the pane's layout. `PaneControl.For<YourRenderer>(id, region)` is for self-contained controls with their own scoped inputs.
- Use `PaneButton.Kind` to express intent, not a feature-specific CSS class. Command and list action groups put `Primary` first (use one task or a related group), keep declaration order among refresh and secondary actions, and put destructive actions last. Keep `Refresh` beside the title of the data it updates: use `PaneListControl.HeaderActions` or a scoped card's `HeaderActions`, and give it a name that identifies the source. Set `Busy` and announce progress in the same view. Put item actions in `PaneListRow.Actions` or the selected item's detail, not the command bar. A `Destructive` style is not confirmation: open the existing review, or use `PaneActionConfirmation` keyed to the subject. Keep grants, approval checks and HTTP antiforgery in their existing handlers and forms.
- On phones or coarse pointers, shared actions and disclosures use at least 44×44 CSS px. Verify narrow wrapping, keyboard focus and larger text when adding custom controls. Use visible text when icons are ambiguous, an explicit accessible name for icon-only controls, and announce loading or failure without hiding the recovery action.
- For a list with a selected-item `Detail`, call `ShowDetail()` from the handler for an explicit selection. On a narrow pane the detail then replaces the list, takes focus and shows a back button (`DetailBackLabel`, "Back to list" by default) that restores the list's scroll, the focused or selected row and the controller's filters; wide panes keep both columns and focus stays put. Override `RailSummary` to name the current view or filter on the narrow rail toggle. Don't call `ShowDetail()` for automatic or data-driven selection, and don't branch on pane IDs; Queue is the reference.
- Use `Handle` for typed callbacks or `Bind(input, handler)` for a button with a typed input. Keep handlers and state in the controller or self-contained control, use the existing scoped inputs and approval paths, and pass the controller's `Lifetime` (or a shorter, linked token) to pending operations. Actions do not select an owner. To open another pane, use the cascaded `PaneNavigation` callback with a `PaneDestination`.

Each pane's canonical URL is `/{RouteSegment}` (`Id` by default). Today is the default at `/`,
and its links use `/today`. Declare detail paths in `IPaneView.DetailRoutes`, relative to the pane
segment, and bind each placeholder with a typed `PaneRouteParameter`. For example,
[`TasksPaneView`](src/TayOs.Panes/Workstreams/TasksPaneView.cs) binds `jobs/{jobId}` to a GUID in
`PaneDestination.ItemId`, [`WeatherPaneView`](src/TayOs.Panes/Weather/WeatherPaneView.cs) binds
`places/{placeId}` to a saved place's canonical numeric ID, and
[`AgentRunsPaneView`](src/TayOs.Panes/AgentRuns/AgentRunsPaneView.cs) binds `runs/{runId}` to a
run's GUID. Bind provider IDs that can contain `/`, `+` or `=` as an opaque key:
[`MailPaneView`](src/TayOs.Panes/Mail/MailPaneView.cs) binds
`accounts/{accountAlias}/messages/{messageKey}`, where the key is the message ID as unpadded base64url
and only the canonical key matches. Bind free text such as an account alias with `PaneRouteParameter.Text`: a
route-safe value (letters, digits, `-`, `_` and `~`, not starting with `~`) stays readable, and any other value, such as
the test provider's `sample:test-provider`, is written as `~` and its unpadded base64url, so every alias has one path.
Mail also binds its Analysis tab as a `{tab}` parameter that accepts only
`analysis`, both alone and in front of the message route, and binds Briefing as `analysis/{view}`, with an optional
`accounts/{accountAlias}`, so a tab, its briefing and a triage message link each have one path. A destination without an `ItemId`, such as a view or section,
links to the pane's own path. Use `PaneNavigation.Navigate` for interactive selection or
`PaneRoutes.Href` for an app-relative anchor; don't build detail URLs by concatenation or use
query parameters for selection. Route shapes may not overlap each other or host endpoints.
Resolve selections independently of filters and list pages through the pane's owner-scoped read
inputs. Treat a missing or inaccessible item identically, cancel obsolete reads, and never run
actions from a route.

Weather and News register their management sections separately from their reader visibility.
Their search, place editing, subscription, credential, publisher and OPML controls stay in
Settings even when their readers have no source and are absent from the rail.

  ```csharp
  protected override IEnumerable<PaneControl> DescribeControls()
  {
      yield return new PaneButtonControl("refresh", PaneRegion.CommandActions,
          new("Refresh sources", Handle(RefreshAsync)) { Kind = PaneActionKind.Refresh });
      yield return new PaneTextControl("status", PaneRegion.Main, Status);
  }
  ```

- Queue puts its counted filters, virtualized job list and selected job detail in the shell's `Rail`, `Main` and `Detail` regions. Accounts puts its connect forms in `CommandActions`, connection outcomes in `Intro`, and its account cards and permission disclosure in `Main`. Each account card puts per-account settings, such as Change access and Calendars, in an `AccountCardSection`: a collapsed-by-default section with a summary header whose open state is remembered per account and section, and which opens itself when its `Attention` flag turns on. Keep HTTP forms in narrow renderers that use the existing antiforgery token and server endpoint; don't replace them with interactive callbacks.
- Calendar puts loading and errors in `Primary` and its schedule with calendar drawer in `Main`. Messages puts view selection in `Rail`, progress and notices in `Top`, its virtualized conversation or digest content in `Main`, and the selected conversation in `Detail`. The controllers own draft and selection state; leaf renderers dispatch typed callbacks.
- News puts view and feed filters in `Rail`, stories or the grouped digest in `Main`, and the selected story in `Detail`. When every story from a source is a feed excerpt, the story list says so once for that source instead of on each row; the story detail still explains it. Refresh digest belongs to the grouped digest, whose state reloads on each visit. News sources Settings owns the separate subscription selection, forms, publishers, and Refresh feeds. Messages similarly puts digest refresh in its Digest view, not over the conversation list.
- In Agent activity, Agent runs puts its view navigation in `Rail`, queued, busy and outcome notices in `Top`, and run history, built-in agents, private agents or schedules in `Main`. The selected run goes in `Detail`, only for run history. The controller owns the selected run, each view's loaded data and unsaved drafts, so switching views keeps drafts and pending actions; it loads each management view when first opened. Copilot sessions puts status filters in `Rail`, its virtualized list in `Main` and the selected session in `Detail`. That detail control is keyed by session, and it stays a narrow renderer that streams output and shows the JSON viewer for tool data and for JSON in prompts and replies.
- Mail puts Inbox filters in `CommandInfo`, folders and mailbox commands in `Rail`, notices in `Top`, and the open view in `Main`. The Inbox list is keyed by folder and refreshes its visible rows without remounting on a data reload. Its selected message is shown in `Detail` only while browsing folders. Cleanup renders a separate control per mailbox; cleanup and briefing still require explicit approval through the existing owner-scoped job handlers.
- Tasks groups saved task lists and refresh actions by connected account in `Rail`, shows the selected list in `Main`, and renders task notes as plain text in `Detail`. The list heading is the only place that names the account and list. Each row is the task title, which opens its notes, and one status or due line such as "Overdue · Dec 20"; Edit, Complete and Reopen live in the notes detail. It reloads from the Tasks change topic; refresh-job progress updates account status without re-reading snapshots.
- Tasks contributes a read-only `TasksTodayCard` to Today's `Side` region. It lists up to eight incomplete tasks that are overdue or due today in the device time zone, overdue first, grouped under one label per account and list, with each account's stale, unavailable or reconnect state. It says nothing is due only when every source is fresh. Tasks and lists open the Tasks tab through a `PaneDestination` (list ID in `Section`, account alias in `Account`, task ID in `ItemId`), which the Tasks tab applies once.
- To contribute a control to Today, return it from the descriptor's `IPaneView.TodayControls`, for example `PaneControl.For<YourCard>("your-card", PaneRegion.Side)`. Contributions with equal `Order` follow pane registration order and then declaration order. `Top` spans the overview, `Primary` is the action area, `Main` is the schedule column, and `Side` follows primary on wide screens and main on narrow screens. Today doesn't reference other pane namespaces.
- Today's setup area uses Settings sections' `ConfiguredWhen` and `SetupActions`. Paused, syncing or broken sources still count when their feature is present. When every section's requirement reports no source, Today leads with **Get started**, headed by the primary choice or else the first available one. Otherwise, including when a requirement can't be read, it shows **Add sources**. Today promotes The Today Paper only once a requirement confirms a source exists. Contributed Today cards render nothing when their owner has no source of their kind; keep recovery, error and access-gap states visible.
- Settings → Providers reads each integration's `Description`, `Capabilities`, and `DevelopmentOnly` from its provider registration. Capabilities describe what a provider contributes, not consent or availability; keep `SetupCapabilities` for source setup and describe any server restrictions in the provider's description. Register goal groups in their owning pane inputs with `TryAddEnumerable<IProviderGroup>` service descriptors. The first matching group in registration order wins; unclaimed providers appear under Other providers and development samples stay separate. A group card also links the Settings sections that name it in `ISettingsSection.ProviderGroup` (see [Settings and visibility](#settings-and-visibility)).
- **The Today Paper** is a separate owner-only route (`/today/paper`). Its curation lives in the `TayOs.Today` module; the host page reads it through Core's `ITodayPaperSource`, `ITodayPaperCurations` and `ITodayPaperSchedule` (`TayOs.Today` namespace). `TodayPaperSource` assembles one typed edition from selected saved calendars, saved Needs you and version-matched briefing summaries, and the saved News digest with current News preferences and statement-level citations. The masthead also carries the day's forecast at the owner's default weather place, read through `IDailyWeather` from the forecast provider; it is never a story or a curation candidate. The forecast provider's required credit (`IForecastFeature.Credit`) is shown in the Weather pane, not in the Paper. Without the Weather module or a default place the masthead leaves it out, and a failed forecast shows a note instead. The edition loads after the browser supplies its time zone; both layouts render the same snapshot. Do not use Today’s refresh paths or fetch full content while reading. The reader can queue curation with the explicit **Curate with Copilot** action, or turn on a **Daily edition** schedule (`TodayPaperSchedule.cs`) with a local time and time zone. The schedule is stored per owner in `today.paper_schedules`; `TodayPaperScheduler` checks every minute for due owners in the system scope, then, in each owner's scope, queues the same job for today's local edition date with request ID `today-paper-daily:<date>`. That per-owner idempotency key keeps restarts, repeated ticks and other instances from queueing a day twice. A `TodayPaperDailyAdmission` policy rechecks the schedule under the queue's owner lock, locks any active curation so the queue acknowledges the scheduled request as that run, and skips the day if a completed curation's saved edition date matches. Missed days aren't backfilled, and a time skipped by daylight saving runs at the first valid minute after it. Both paths run a `CurateTodayPaper` job (`TodayPaperCuration.cs`), which sends bounded candidates (calendar facts, Needs you metadata and saved summaries, attributed News statements, never full bodies) to Copilot, validates its references, lead, priorities, layout and standfirst, then reads any nominated email through `IMessageBodyFeature` only after rechecking its owner-scoped mailbox and content version. Source access is rechecked before the prompt is sent and before the result is saved, and the run keeps no Copilot session files; its Copilot session is journaled like other jobs'. The selected stories, full text and forecast are saved as the job result's `todayPaper` section, and the page rebuilds the curated edition from that snapshot. A failed or unavailable run leaves the last curated edition for the day, or the saved-source edition, in place. A recommended layout applies until the reader picks one. **Legal print preview** shows the selected edition on one sheet of US Legal paper (8.5 × 14 in, portrait) with a **Print this edition** action. `TodayPaperSheet` renders the print composition, and `today-paper.js` clones it into a sheet laid out at print size and fonts (`today-paper.css`), then measures each column. In Desk Edition, the feed and Inbox sections can move under either column first. While a column still overflows, it removes the lowest-priority optional matter in that column: feed stories, then Needs you items, then calendar names and locations. Only then does it replace the lowest-priority full message with its labeled saved summary or subject. A full message taller than a whole column is shortened first. The lead, each event's time and title, and nominated messages are never removed, and nothing is clipped, scaled or split. The sheet and the preview list what was left out or isn't in full. If required content still doesn't fit, the preview explains why, **Print this edition** stays disabled and printing produces only that explanation. Switching layouts measures the same snapshot again without curating. `TodayPaperPrintTests` prints both layouts with Chromium and checks the PDF itself.
- Exercise the controller through the shared shell in bUnit using fake inputs. Assert the rendered regions and order, drive actions through the rendered controls, and verify the relevant state across refresh. For composition, see [`PaneViewCompositionTests`](tests/os-web.Tests/PaneViewCompositionTests.cs), which registers a fake Settings view and checks its custom control, action routing, error isolation and owner remount. [`TodayTabTests`](tests/TayOs.Panes.Tests/Today/TodayTabTests.cs) shows how to register fake contributors and verify their placement and order without changes to Today.

### Adaptive Cards

Use a `PaneCardControl` for read-only, structured output whose shape comes from an agent, job, or module. Keep typed controls for app-owned UI, stateful interactions, high-volume lists, and anything involving permissions or approvals.

```csharp
using TayOs.Cards;

var card = Card.Create().Text("**Daily briefing**", heading: true)
    .Facts(new Fact("Unread", "12")).Build(fallbackText: "Daily briefing: 12 unread");
var control = new PaneCardControl("briefing", PaneRegion.Main, card);
```

For a module-owned Today card, implement `ITodayCardContributor` from Core and register it with
`builder.TayOs.AddTodayCardContributor<T>()` from `TayOs.Plugins`. Each scoped contributor describes
its stable, app-unique ID, `TodayCardPlacement`, order, refresh topics and fallback text, then returns
a `Card` from `GetCardAsync` with that fallback passed to `Build`. Today reloads that card only for
its declared topics, isolates a failed contribution with its fallback text, and clears cached cards
when the pane owner changes. The contributor uses the handed user, not an owner ID from the caller.
Existing Razor Today cards do not need to be converted.

For incoming JSON, use only `CardParser.Parse(json)`. On `CardParseResult.Success`, use the returned `Card`; on `CardParseResult.Failure`, use the typed `Reason` and show the source's plain-text result or an explicit unavailable state. For generated output, put `<CardView Model="card" />` inside `CopilotOutput` in the presenting control to preserve the provenance label. Each `CardView` has its own error boundary and shows the card's fallback text (or an unavailable message) if rendering fails.

The supported Adaptive Cards subset accepts versions 1.0–1.5 and these elements:

| Element | Supported | Builder |
|---|---|---|
| `TextBlock` | `text`, heading `style`, `isSubtle` | `Text(…)` |
| `FactSet` | `facts` with `title` and `value` | `Facts(…)` |
| `Container` | nested `items`, `style` | `Container(…)` |
| `ColumnSet` | `columns` with `items`, `style`, and `width` of `auto`, `stretch` or a weight (pixel widths render as `auto`) | `Columns(…)` |
| `Table` | `rows` of `cells` with `items`, `firstRowAsHeader`, `showGridLines` (column widths are left to the browser) | `Table(headers, rows…)` |
| `RichTextBlock` | `inlines` of strings or `TextRun`s with `weight: "bolder"`, `italic`, `strikethrough`, `underline`, `fontType: "monospace"`, `isSubtle` | `RichText(…)` |
| `Image` | `https` `url`, required `altText`, `size` | `Image(…)` |
| `ActionSet` | see [Card actions](#card-actions); card-level `actions` render as a trailing action set | `ActionSet(…)` |

Text, facts and text runs support non-nested `**bold**`, `*italic*`, and `` `code` ``; all text is encoded. HTML in renderable fields is rejected. Other inline Markdown isn't rendered. Container and column styles use dashboard theme tokens and status tones; card-supplied colors, highlights, background images and pixel sizes are ignored. Columns stack when the card is narrower than 30rem, and tables scroll horizontally in a focusable, labeled region with `th scope="col"` headers.

Images load only from approved sources, so a card can't load tracking pixels. An `Image` without `altText` fails with `CardFailure.MissingAltText`, and a source that isn't an absolute `https` URL without credentials fails with `UnsafeUrl`. `CardImagePolicy` approves a source only when its host is listed in `Cards:Images:AllowedHosts` (`images.example.com` or `*.example.com`), and fetches approved sources through `Cards:Images:ProxyUrl` as its `url` query parameter when a proxy is configured. A proxy never makes an unlisted source eligible, and nothing is allowed by default. The browser never contacts the source or the proxy: the host's `ICardImageStore` fetches approved images on the server, without cookies, credentials or redirects, only from public addresses (the configured proxy may be private), within 10 seconds including queue time, 5 MB and 32 pending downloads. It keeps PNG, JPEG, GIF and WebP images (checked by signature, never SVG) in a bounded 64 MB memory cache for the source's `max-age` or `Expires`, at most 1 hour, and doesn't keep `no-store`, `no-cache` or already-stale responses. Cache entries and keys belong to the owner who loaded them, so a signed or owner-specific source is never readable by another owner. The card renders the cached copy from the owner-authorized `/cards/images/{key}` endpoint under a random key; an unknown, expired or other owner's key returns 404. If a lazy image's entry expired before the browser requested it, the card asks once for a fresh URL. Blocked images, images that can't be fetched and images that fail to load show their alt text, and failed fetches aren't retried for a minute.

#### Card actions

Cards support `Action.OpenUrl`, `Action.Submit` and `Action.Execute`, with `title`, `isEnabled`, and `positive` or `destructive` style. Both render as `PaneButton`s. Other action types use their `fallback` action or are dropped.

- `Action.OpenUrl` accepts only absolute `https` URLs without credentials; anything else fails with `CardFailure.UnsafeUrl`. Links open in a new tab with `rel="noopener noreferrer"`.
- `Action.Submit` and `Action.Execute` carry only a `verb` (lowercase dot- or dash-separated, such as `mail.archive`) and an optional flat `data` object of up to 16 string, number or boolean values. Invalid verbs fail with `InvalidAction` and other payloads with `InvalidActionData`. Limits are in `CardActionRules`. A submit action without a verb uses its fallback.
- Build actions with `CardAction.OpenUrl(…)` and `CardAction.Submit(…)` in `Card.Create().ActionSet(…)`; the builder applies the same rules.

A pane enables submit actions by passing its dispatch to the control: `new PaneCardControl(id, region, card) { Actions = CardActions }`. `ControlPane.CardActions` runs each action through the pane's `Handle(...)`, in the circuit's user scope, with the pane's `Lifetime` token, so actions are cancelled when the pane is disposed. Actions captured for a previous owner are refused. A verb with no registered handler, or a card without `Actions`, renders its submit buttons disabled. Links don't need a handler.

Register one scoped handler per verb, next to the feature that owns it. A module uses
`builder.TayOs.AddCardActionHandler<T>()` from `TayOs.Plugins`:

```csharp
internal sealed class ArchiveCardAction(IMailArchive archive) : ICardActionHandler
{
    public string Verb => "mail.archive";

    public async Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken)
    {
        if (!request.Data.TryGetValue("messageId", out var id))
            return CardActionResult.Failed("This card is missing its message.");
        return await archive.ArchiveAsync(user, id, cancellationToken)
            ? CardActionResult.Done("Archived.")
            : CardActionResult.Failed("The message couldn't be archived.");
    }
}

builder.TayOs.AddCardActionHandler<ArchiveCardAction>();
```

A handler must treat the request as untrusted input. Validate the data, use the `ITayOsUser` handed to `RunAsync` (never an owner from the card or DI), and keep every server-side capability, connected-account grant and explicit-approval check the typed path already has. A card can request an action but can never approve one: a mailbox or calendar change that needs approval must still go through its approval flow. The returned message is shown as plain text below the actions.

Test action validation in `CardParserTests` and dispatch through a fake pane with a fake handler in `AdaptiveCardTests`.

JSON input is limited to 64 KiB of UTF-8, 40 levels of JSON nesting, 16 levels of rendered elements, and 128 typed nodes excluding the outer card (including fallback candidates, typed nodes in ignored fields, and columns, rows, cells and inlines that omit their type). An unsupported element or unmet `requires` uses its replacement, honors `"fallback": "drop"`, or propagates to its parent; at the card root it uses plain `fallbackText` or fails. A column or table cell with unsupported content uses its own `fallback` (a replacement or `"drop"`) before its `ColumnSet` or `Table` falls back, and every child is still validated first. A newer card version uses plain `fallbackText` if present. Invalid JSON, HTML in supported text, and exceeded input bounds aren't recovered with fallback.

Test validation in `tests/TayOs.Core.Tests/CardParserTests.cs` and rendering through a fake shared-shell contribution in `tests/TayOs.Panes.Tests/AdaptiveCardTests.cs`.

#### Job result cards

A job handler, including one in a module, can attach a card to its result and to each recommendation. Build it with `Card.Create()` and save it with `JobResult.WithCard(card)` or `RecommendationItem.WithCard(card)`, which write the card's Adaptive Card JSON with `CardWriter.Write`:

```csharp
var recommendation = new RecommendationItem(id, "Archive newsletters", "Five weekly digests")
    .WithCard(Card.Create().Text("Archive newsletters", heading: true)
        .ActionSet(CardAction.Submit("Archive", "mail.archive", new Dictionary<string, string> { ["messageId"] = messageId }))
        .Build("Archive newsletters: five weekly digests"));
var result = new JobResult(summaries, [recommendation], 1, 0).WithCard(resultCard);
```

The optional `CardJson` fields are saved in `Jobs.Result` only when set, so results saved before cards load and show as they did. `WorkItemProgress.ResultCardJson` carries the result's card to panes. The Queue job detail shows the result card in place of its summaries and each recommendation's card in place of its title and description. Today's Recommended actions and Mail's Copilot summary do the same. `CardWriter.Write` refuses a card whose JSON exceeds the parser's 64 KiB limit. Each pane reads the JSON with one `StoredCards` per pane or component, calling `NextRender()` before each render's reads so shown cards keep their action state; it uses `CardParser.Parse`, and a missing or invalid card shows the plain list instead and doesn't affect the rest of the view. Today keeps its shared list when no recommendation has a valid card. Submit actions run only through the pane's `CardActions` and a registered `ICardActionHandler`; unregistered verbs render disabled. Keep the title, description and summaries meaningful, because they're the fallback.

Mail's selected-message summary saves a card with the summary and facts for who's asking, what and when it's due, and the Copilot cleanup chat saves its reply as a card with what Copilot looked up and proposed. Neither card has actions; cleanup changes still go only through the typed preview and its approval. The Copilot sessions pane shows a tool result as a card only when the result itself is a valid Adaptive Card, without action dispatch, and keeps the JSON tree for everything else.

### Pane layout components

Build pane UIs from the shared components in `src/TayOs.Panes/Layout` (namespace `TayOs.Components.Panes.Layout`), so every pane looks and behaves the same:

| Component | Use |
|---|---|
| `PaneLayout` | Underlying shell with `CommandBar`, `Rail`, main content and `Detail` slots. It responds to the pane's own width (a `pane` container query), not the viewport: under 56rem a pane with both a rail and a detail folds the rail behind a labeled toggle above side-by-side list and detail, and under 48rem the regions stack, the rail sits behind its toggle before the content and opens as a sheet over the list with a Done button (Escape or a tap outside also closes it, focus stays inside while it's open and returns to the toggle), an unselected placeholder detail is hidden and selection switches between the list and its detail. `PaneControlShell` fills these slots and owns the control layout. |
| `PaneCommandBar` | `role="toolbar"` header with a title, an optional badge, filters (child content) and `Actions`. |
| `PaneRail`, `PaneRailSection`, `PaneRailItem` | Navigation between views or filters, with `aria-current`, counts and an optional footer. |
| `PaneDetail` | Detail or reading pane for the selected item, with a placeholder when nothing is selected and an actions toolbar. Set `EmptyState` to `loading` or `notice` when `EmptyText` reports progress or a failure, so narrow panes don't hide it as an idle placeholder. |
| `PaneState` | Empty, loading, notice and error messages with the right ARIA role, a `data-state` value and an optional retry action. |
| `PaneCard` | Card landmark with a labelled, focusable fragment destination, optional count, and opt-in body collapse. Use a stable `HeadingId` to remember its state in the browser. |
| `PaneCardList` | Renders the first five items by default (override with `Limit`) and offers Show all / Show fewer when needed. Give it a stable `ListId` for its separate browser preference. |
| `PaneTree` | Keyboard-navigable, filterable `PaneTreeNode` hierarchy with independent optional checkboxes. Give nodes stable keys unique within the tree. Own `CheckedKeys` in the caller and update them in `OnCheckChanged`. Supply eager `Children` or mark a node `HasUnloadedChildren` and provide `LoadChildren`; filtering and checked-descendant indicators use known nodes. Use `@key` on the component when switching datasets to reset cached children and expansion. |
| `CopilotOutput` | Container that marks content as generated by Copilot. |
| `StatusChip`, `StatusTones` | Status pills, plus one tone per job status. |

Keep components small and single-purpose. The controller owns feature data and lifecycle; the shared control shell owns composition, layout, and per-control error boundaries. Presentational components take parameters and `EventCallback`s. Put async workflow state in a plain class owned by the controller or component (for example [`InboxBriefingState`](src/TayOs.Panes/Mail/InboxBriefingState.cs)); track selection changes and cancel obsolete work on input changes or disposal. Use CSS isolation per renderer and `Virtualize` for long lists.

`JobLogState` owns the selected job's log request and terminal-result cache. The dashboard's per-`Home` `DashboardJobWatcher` owns the current owner's job snapshot. It watches only the Jobs topic and re-renders the dashboard only when the snapshot changes. On an owner change, the shell keeps the selected tab but remounts the pane to clear the previous owner's state. Neither unit owns durable job state or approvals.

Panes reload their own saved data by watching the topics it comes from. In the controller, call `Watch(topic, reload)` during initialization, or pass several topics to reload once for any of them. The watch follows the cascaded user's changes through `User.Changes`, runs the reload on the renderer, re-renders afterwards and stops when the pane is disposed. Overlapping changes run one more reload. Handle expected failures inside the reload through `IPaneFailures`; anything it throws reaches the error boundary. Mail, Calendar, News, Today, Queue and Accounts watch the Inbox, Calendar, News, Jobs and Account topics they show. Override `DisposeControls()` for additional controller cleanup; `ControlPane` cancels `Lifetime` automatically.

Stores publish through `IOwnerChangePublisher` after the write commits. `ChangeTopic` is a
case-sensitive name, optionally narrowed to one connection alias. Consumers use the scoped
`IOwnerChanges.Watch(topic)` before reading, then get a fresh one-shot token after each
invalidation. An alias-specific publish also wakes the owner's broad topic, but not another
alias or user. Signals are local to the process; tokens also expire after five seconds so reads
catch changes from other replicas. For example, Mail watches Inbox and Account to refresh its
saved Inbox and the available connections. A bound `IConnectedAccount` carries its account
topic's `ChangeToken`; discard it on invalidation and resolve it again. The job worker and Inbox
triage scheduler keep separate wake-up signals.

`TayOs.Panes` ships its scoped CSS as static web assets. [`App.razor`](src/os-web/Components/App.razor)
loads the host's `TayOs.styles.css` bundle, which imports the pane styles from `_content/`, alongside
`theme.js` and `themes.css`. Today serves its time-zone module at `_content/TayOs.Panes/today.js`.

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
with the handed user's [`IUserData`](src/TayOs.Plugins/TayOsDbContextBase.cs); stores open and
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
to recover an ambient owner. See [Feature hosts and feature chains](#feature-hosts-and-feature-chains).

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

## Dashboard themes

The web app uses standard CSS custom properties in two stylesheets, loaded from `App.razor`:

- `src/os-web/wwwroot/themes.css` holds the color palettes (`data-theme` on `<html>`): semantic
  color tokens such as `--surface`, `--text`, `--accent` and the `--shadow` color. Palettes hold
  colors only.
- `src/os-web/wwwroot/designs.css` holds the design style (`data-design` on `<html>`): shape,
  elevation, typography, density, strokes, focus and interaction states. Taylor is defined on
  `:root` and `:root[data-design="taylor"]`, so it's the fallback when there is no attribute.
  Each other style overrides the tokens in its own `:root[data-design="..."]` rule.

Shared form controls live in `app.css`; Blazor's isolated styles handle component layout and
consume the same tokens. Any style works with any palette, so design tokens reference palette
colors rather than defining their own.

| Group | Tokens |
|---|---|
| Shape | `--radius-xsmall`, `--radius-small`, `--radius`, `--radius-large`, `--radius-pill`; component shapes `--radius-button`, `--radius-field` (text fields and selects) and `--radius-card` |
| Surfaces | `--surface-card`, derived from palette colors |
| Elevation | `--elevation-1` (raised controls), `--elevation-2` (dialogs), `--elevation-3` (popovers and toasts), `--elevation-bar` and `--elevation-sheet` (bottom-docked surfaces) |
| Typography | `--font-body`, `--font-heading`, `--font-mono`, `--heading-weight` (H1), `--subheading-weight` (H2–H5) |
| Density | `--control-height-small`, `--control-height`, `--control-height-large`, `--field-min-height`, `--control-padding`, `--touch-target`, `--space-1`…`--space-6`, `--workspace-width`, `--gutter`, `--panel-padding` |
| Strokes and focus | `--control-border-width`, `--focus-ring`, `--focus-ring-width`, `--focus-ring-offset`, `--focus-ring-inner` (optional inner stroke for shared controls) |
| Selection | `--selected-indicator-width` (inset bar on the current row), `--selected-ring-width` (inset ring on the selected item) |
| States | `--state-hover` and `--state-pressed` (neutral controls), `--state-hover-accent` (accent-tinted controls), `--state-hover-filled`, `--state-hover-filled-text` and `--state-hover-filled-button` (filled primary links and pane actions, their text, and native filled buttons) |

**Panes use tokens only.** Pane and shell styles take radii, shadows, font stacks, control
heights, focus rings and hover backgrounds from these tokens, never literal values; `0`, `none`,
`inherit` and `50%` circles are fine. No pane, controller or renderer switches on the design
style or palette. `DesignTokenStyleTests` fails when a stylesheet adds a literal `border-radius`,
`box-shadow` or `font-family`. The printable Today Paper, the weather radar map and calendar
swatch colors keep their own styling and are excluded.

The color theme is browser-local (`theme.js`, `taylor-os.theme`). The design style is an owner
preference saved to the account. `wwwroot/designs.json` is the static, data-only catalog of styles:
each entry's stable `id` and `displayName`, in picker order, with the default first. The host embeds it
(it isn't served) and registers it as `DesignStyleCatalog`. `user.Design` (`IUserDesign`) reads the
owner's effective style and saves a new one through `user.Data`, rejecting IDs the catalog doesn't list;
the platform stores it in `dashboard_preferences` and publishes `IUserDesign.Changed` after the
commit. `App.razor` renders the signed-in owner's style as `data-design` before first paint; a missing
or unrecognized value renders the default, and signed-out pages render none. `DesignStyleSync` in the
layout applies later changes to an open dashboard. Browser storage is never read for the design.
To add a style, add a `:root[data-design="..."]` rule to `designs.css` that sets only tokens and an
entry to `designs.json`; no C# or pane changes are needed.

Keep literal palette colors out of pane styles. To add a theme, add a `:root[data-theme="..."]`
rule in `themes.css` and a matching picker entry in `theme.js`. Set `color-scheme` for native
form controls and check text, controls, and focus contrast on every surface. Fonts come from
local system font stacks only; don't add web fonts or external requests.

## Prerequisites

- .NET 11 SDK. `global.json` selects `11.0.101` or a newer 11.0 feature band.
- [Aspire CLI 17.0.2](https://aspire.dev/get-started/install-cli/) for building and running the AppHost
  and running the .NET tests. The CLI bundle supplies the Aspire dashboard and orchestrator.
- A running container runtime (Docker or Podman) for the local AppHost and container-backed tests.
  The database-free unit suite does not start containers.
- Node.js 24, for the Delivery board extension tests (`npm test`) and typecheck (`npm run typecheck`).

## Run locally

From the repository root, trust the development HTTPS certificate and start the AppHost.
Use `--isolated` in a worktree so Aspire can allocate ports and keep secrets separate:

```bash
dotnet dev-certs https --trust
env Copilot__UseGitHubCliToken=false 'Parameters__authelia-password=taylor-os-local-only' \
  aspire start --isolated
```

On an ordinary checkout, `aspire start` also works and keeps the dashboard OAuth port stable
(`7097` by default). The example password is only for the loopback development issuer; never
reuse it on a shared server. The example disables the GitHub CLI token fallback. To leave Copilot
unconfigured, also leave its explicit token environment variable and secret parameter unset.

For Visual Studio debugging, select `TayOs.AppHost` and its `https` launch profile. It loads
the AppHost's Development user secrets and opens the Aspire dashboard at `https://localhost:17097`.

Aspire starts PostgreSQL, Redis (`cache`), Authelia and the web app,
and prints the dashboard URL. In Aspire's dashboard, open the **HTTPS** `os-web` endpoint
and sign in as `developer`. To set a known local password for either start mode, supply
`Parameters__authelia-password` in the AppHost environment before starting. Otherwise Aspire
generates it. For a non-isolated run, find `Parameters:authelia-password` with
`dotnet user-secrets list --project src/TayOs.AppHost` (this also prints other AppHost secrets).
To replace the default account, configure `Authelia:Users` entries with `Username`,
`DisplayName`, and `Email`. These local accounts share the `authelia-password` parameter.
The sign-in name in the dashboard masthead opens the Settings index. Under Appearance you can change
the browser-local theme and your account's design style, or sign out. The dashboard's Manage panes stay in the dashboard.
The Redis container is used only by this AppHost; see
[Shared cache](src/os-web/Data/README.md#shared-cache) for what may be cached.

Once `os-web` is healthy, open **Manage (pgweb)** on the `postgres` resource in the Aspire
dashboard to browse schemas, tables, and columns. PgWeb connects to `taylordb` automatically with
the local PostgreSQL administrator login. Its `--readonly` flag only limits queries sent through
PgWeb's own interface; it doesn't reduce the login's database privileges. Its loopback port is
assigned by Aspire, and the viewer runs only in local development: it isn't included in published
deployments, the disposable sign-in test, or the `Testing` environment used by Aspire tests.

[`Program.cs`](src/TayOs.AppHost/Program.cs) declares the dashboard and its dependencies.
Local runs add Authelia with `AddAuthelia()` and connect the dashboard with `WithReference(authelia)`.
`TaylorOsTestOidc:Enabled` adds a second web client for wrong-issuer checks; normal runs don't
register that client.

Both HTTPS endpoints use the ASP.NET Core development certificate. If the browser still does not
trust it, restart the browser after trusting it. Aspire allocates the Authelia
port by default; set `Authelia__Port` to an available port if you need a stable issuer across
runs. This local one-factor account is not part of the production stack. Use `aspire stop` to
stop the local app.

Keep runtime dependencies in the AppHost (`AddDotnetProject`, `AddContainer`, `WithReference`) instead of
hardcoding URLs or connection strings in the app.

## Configure optional integrations

Server configuration makes an integration available; it does not grant permission to run for a user.
Each owner opts in under **Settings → Providers**. Existing connections, feeds, and places do not
imply consent. GitHub Copilot and embeddings are separate choices.

### Try Tasks, Mail, and Calendar without connecting an account

In Development (including local Aspire), open **Settings → Providers**, select **Enable Test provider**,
then enable **Sample Tasks**, **Sample Mail**, or **Sample Calendar** independently. In the corresponding
pane, refresh **Test provider (sample account)**. Tasks includes open and completed examples with
date-only and timed deadlines. Mail includes a populated Inbox with synthetic message details.
Calendar includes upcoming timed and all-day events; its selected calendar also appears in the live
Today agenda. These fixtures are read-only. Refreshes need no OAuth, credentials, additional resource,
or AI call, and samples are not copied into saved Today Paper editions.

The provider and each feature start off and are saved per user. Disabling a feature hides its data
without affecting the other features. Disabling the provider hides all samples without resetting
the feature settings. The provider and its data are unavailable outside Development, even if the
database was previously used in Development.

### Try Weather without a live forecast service

In Development, enable **Test provider** and **Sample Weather** under **Settings → Providers**.
Open **Weather** and choose **Sample Weather Place**. It shows synthetic current conditions and
hourly and daily forecasts in your preferred units, located in Seattle with times in Pacific time. No live provider configuration or calls are
needed. Radar and alerts are not covered. The read-only sample is not a saved place or a default.
Disabling Sample Weather or the Test provider hides it without changing your real places or preferences.

### Try News without an external feed

In Development, enable **Test provider** and **Sample News** under **Settings → Providers**.
**Sample News (Test provider)** appears alongside your other News sources. In **News**, select
**Refresh** to load three fictional stories and select any story to read its local excerpt.
Sample stories have no external links, are not sent to AI summaries, and require no URL, login,
or network setup.

Sample News starts off and is independent of the other sample settings. Turning it off or
disabling the Test provider hides the source and saved stories without affecting your other
feeds. Re-enabling restores the same source and stories. They're never shown outside Development.

### Registering integrations

Account registrations declare provider identity automatically. Other provider registrations call
`AddIntegrationProvider` with a stable ID and display name. Check `user.Providers.RequireEnabledAsync`
with that metadata just before dispatch, including from jobs and previously bound features. Read the
handed user; never infer consent from credentials, grants, or saved provider state. Preserve the
usual configuration, grant, approval, and revision checks.

- **Connected accounts:** Development Authelia signs you into Taylor OS; it does not grant mailbox
  or calendar access. To try those integrations locally, configure the Microsoft or Google OAuth
  parameters in the [connected-account setup](src/os-web/Data/README.md#connected-outlook-and-gmail-accounts).
  Register the exact callback origin shown by the `os-web` endpoint and connect an account in
  **Settings → Accounts**. A randomized port changes that callback, so use a stable local endpoint for
  repeated OAuth testing. Use fake providers for automated tests.
- **Copilot SDK:** `TayOs.AI`'s `CopilotAgentFactory` adapts the SDK for job handlers, which call it through `IChatClient`.
  The AppHost prefers the `Parameters:copilot-github-token` secret, then `COPILOT_GITHUB_TOKEN`,
  then, in local run mode only, the optional `gh auth token` fallback. Hosted containers use
  `COPILOT_GITHUB_TOKEN`. It's one server credential with Copilot access, not the dashboard
  user's OIDC identity or connected-account grant. Unconfigured Copilot jobs fail with an
  actionable message. See the [SDK and token policy](src/os-web/Data/README.md#copilot-job-handlers).
- **News:** Public RSS and Atom feeds don't require a provider token. For private feeds, see
  [News data sources](src/os-web/Data/README.md#news-subscriptions).
- **Weather:** Start the AppHost with `Weather__AllowNonCommercialOpenMeteo=true` for a non-commercial
  local run. The AppHost models Open-Meteo's geocoding and forecast APIs, NOAA/NWS radar and NWS
  alerts as separate external resources.
  Leave it off for everyday development and use fake HTTP responses and pane inputs in tests.
  See [hosted Weather](deploy/OPERATIONS.md#hosted-weather) for terms and quotas.
  Open-Meteo maps its weather codes to Core's `WeatherCondition` for current, hourly, and daily
  readings. Missing conditions stay null; unrecognized codes become `Unknown`. Open-Meteo
  supplies daylight (`IsDay`) for current and hourly readings only. Weather and Today can use
  `WeatherConditionLabel` in `TayOs.Panes` for the same accessible label and local icon.
  Both show hours with `WeatherHourlyStrip`; Today's card passes `Compact` for the next
  `WeatherTodayCard.HourCount` hours with only the sky, temperature and precipitation chance.
  NOAA/NWS radar and base-map PNGs are kept in a bounded, process-local cache after validation.
  The dashboard uses opaque same-origin image URLs; the owner-authorized endpoint only reads that
  cache and requires browser revalidation. A cache miss returns 404 without contacting NOAA.

The Inbox semantic index is off by default. To enable it, supply `EMBEDDINGS_ENDPOINT`
(the complete HTTPS OpenAI-compatible embeddings API URL, or loopback HTTP for local
development), `EMBEDDINGS_MODEL`, and `EMBEDDINGS_KEY` to the AppHost. It forwards the key
as an Aspire secret parameter. `EMBEDDINGS_DIMENSIONS` is optional (1–2000); set it when
known so unchanged messages aren't regenerated on every sync. `EMBEDDINGS_SIMILARITY_THRESHOLD`
is optional (greater than 0, at most 1; default 0.85): the cosine similarity at which cleanup
previews join groups by meaning and keep rules protect close neighbours. With embeddings
configured, Mail also offers **More like this**. A partial or invalid setup
logs the missing setting names or invalid setting, never the key. Sync jobs enqueue
owner-scoped embedding jobs only when configured. Provider timeouts, transport failures,
and temporary HTTP errors use the durable job retry policy; cancelling a job does not retry it.
Mail stores embeddings as `float[]` and uses the `TayOs.Plugins` vector query contract.
`TayOs.Data.Postgres` maps those values to pgvector and translates cosine distance in PostgreSQL.
The PostgreSQL image must include pgvector; the Mail baseline in `TayOs.Data.Postgres` creates
the extension and an HNSW index for 1536-dimensional embeddings. Other dimensions use
exact nearest-neighbor search.

### Health, telemetry, and HTTP policy

The web host exposes anonymous, status-only `/alive` and `/health` endpoints. `/alive` only checks
the process. After startup migrations, `/health` uses the built-in EF Core context check to test
PostgreSQL connectivity on a dedicated, unpooled connection. It doesn't call identity or data
providers or depend on the optional Redis cache. The AppHost uses `/health` for resource readiness.

The Aspire dashboard receives inbound HTTP traces and HTTP-duration and .NET runtime metrics when
`OTEL_EXPORTER_OTLP_ENDPOINT` is set. Request telemetry includes only the method, static route
template and response status, not actual URLs, route values, headers, exceptions or bodies.
The exporter does not collect outbound HTTP, database, or Redis traces, or application logs. Logs
still go to the normal process output. See [Monitoring](deploy/OPERATIONS.md#monitoring) for self-hosting.

Standard HTTP resilience is opt-in, not a factory default. Only the dedicated Graph and Google
calendar read clients use it: one retry for transient GET/HEAD failures, leaving HTTP 429 to
the existing job policy. Keep their handlers separate so a circuit opened for one provider doesn't
affect the other. Calendar token refresh goes through the account binding's token source, which
shares the Inbox sync client; it and the Outlook preview/apply client each have their own deadlines
and no retry pipeline because token exchanges and confirmed writes must not be replayed. Mailbox writes, OAuth backchannels, and
embedding POSTs also stay outside standard resilience.

Public News uses a dedicated named `IHttpClientFactory` client with no automatic redirects,
cookies, proxies, service discovery, or request logging. The singleton fetcher keeps one handler
and its sockets recycle after two minutes. Configured internal feeds instead keep a separate
handler and socket pool per owner and exact allowlisted URL, pinned to its configured LAN address
without DNS or redirects. Neither feed transport uses standard resilience: the fetcher owns
redirect validation, per-origin pacing and Retry-After, its end-to-end deadline, and deciding
when to attach credentials.

Approved one-click unsubscribe requests use their own named client
(`IOneClickUnsubscribeSender.HttpClientName`) with no redirects, cookies, proxies, activity headers or
request logging, and a 10-second timeout. Its connections dial through `PublicDestinationPolicy`, so
private and loopback addresses are refused after DNS resolution. It sends one form POST, never reads the
response body and has no retry pipeline: a request that may have been sent is recorded as unknown and is
never replayed.

## Build and test

```bash
dotnet build taylor-os.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet test taylor-os.slnx --filter 'Category!=Integration'
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'FullyQualifiedName~PaneViewRegistrationTests'
dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj
dotnet test taylor-os.slnx --filter 'Database=Postgres'
dotnet publish src/os-web/os-web.csproj -c Release -p:UseAppHost=false
npm test
npm run typecheck
```

In the web publish output, check `wwwroot/TayOs.styles.css` and its `_content/` RCL imports, `wwwroot/theme.js`, `wwwroot/themes.css`, and `wwwroot/_content/TayOs.Panes/today.js`. The Container workflow builds the production image on dashboard pull requests without publishing it.

With any container runtime Aspire supports and a trusted developer certificate
(`dotnet dev-certs https --trust`), the web tests start the AppHost's disposable PostgreSQL,
Redis, and Authelia through Aspire automatically. No connection string or accounts are required.
Without a container runtime the integration tests fail; use `--filter 'Category!=Integration'`
to select the non-integration tests, or run the standalone Core and Data unit projects without Aspire. See
[the web test README](tests/os-web.Tests/README.md).

Modules and providers model their own tables with EF Core and `TayOs.Plugins` only. The host selects
PostgreSQL with `AddPostgres()`. The provider configures the migrations assembly for the platform and
plugin contexts. All production migrations, snapshots and provider factories live under
`src/TayOs.Data.Postgres/Persistence`. Migration IDs and history tables stay independent of the assembly name. See the
[database guide](src/os-web/Data/README.md) for schema, startup migration and protection rules.

### Adding migrations

**One-time database reset ([#469](https://github.com/twsouthwick/taylor-os/issues/469)).** Existing
local and hosted Taylor OS databases created before the new `InitialCreate` migrations must be
dropped and recreated. There is no in-place upgrade and existing rows are not retained. For the
default local AppHost, stop and restart it to get fresh disposable PostgreSQL. If you configured
persistent PostgreSQL, stop the app and drop and recreate only its Taylor OS database. See the
[hosted reset instructions](deploy/OPERATIONS.md#upgrades-and-reviewed-ef-migrations).

Before making schema changes in a worktree, create the ignored `.tayos-test-db` marker at the
checkout root for local extension tooling. Use `aspire start --isolated` to verify the app with
its own PostgreSQL container; never use a shared database to test migrations.

The platform baseline creates only platform tables in PostgreSQL's `public` schema; every plugin
baseline creates its own tables in its own schema. Keep these new baselines and all later shipped
migrations unchanged. Add a named migration for each platform schema change. From the repository root:

```powershell
dotnet tool restore
dotnet ef migrations add <MigrationName> --project src/TayOs.Data.Postgres --startup-project src/TayOs.Data.Postgres --context TayOsDbContext --output-dir Persistence/Migrations
```

The design-time factory (`TayOsDbContextDesignFactory`) doesn't connect when scaffolding or
checking snapshots. CI checks the platform model and every registered plugin migrations context
without a database. `DatabaseMigrator` is the only migration runner; it applies the platform first
and then the registered plugins in dependency order.

### Database model plugins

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
   [`PostgresPluginMigrations`](src/TayOs.Data.Postgres/Persistence/PostgresPluginMigrations.cs). The factory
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
`user.Tasks.Snapshots` supplies the saved lists, last-good time and source status without making
provider reads, and Tasks jobs read the same stores from `JobContext.User`. Watch
`TaskChangeTopics.Sources()` and account changes when displaying that data.

User-initiated writes pass the snapshot's `TaskSourceKey` and the selected list or task (and its
version for existing tasks) to `user.Tasks.Mutations`. The provider's write feature prepares its token
before the owner lock, then sends one request under the lock with no retry. An unconfirmed outcome
requires a fresh read, never a replay. Date-only values never shift; classify timed values with
`TaskDue.InTimeZone`. A timed value can be kept unchanged or replaced with a date-only value or
no due date, but never sent as a timed write.

Google Tasks binds both features from `GoogleAccountFeatures`, covered by `tasks.readonly` (read) and
`tasks` (write). Reads page through every list and task, including tasks assigned from Docs or Chat, skip deleted and hidden tasks, and read `due`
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

`TayOs.Traffic` owns `traffic.cameras`, with its own `traffic.__ef_migrations_traffic` history. The host adapts
`user.TrafficCameras` and the registered `ITrafficCameraCatalog` to `/settings/traffic-cameras` in
`TrafficPaneSource`. The Traffic group in Settings › Providers links to **Traffic cameras** and claims
providers declaring `ITrafficCameraCatalog` in their capabilities or setup capabilities. The catalog is read only after
the owner enables its provider. When the provider is off, the camera page links back to that group. Saved cameras the
enabled catalog no longer lists are marked and can still be removed.

The **Traffic** pane, registered after Weather, shows each saved camera's current snapshot in saved order through the
registered `ITrafficSnapshotReader`, which the same `TrafficPaneSource` adapts. It's shown once the owner has saved a
camera; with the provider off it links to the Traffic cameras tab instead. `TrafficTab` re-reads snapshots every two
minutes on the injected `TimeProvider` and on **Refresh**. The provider decides whether a read reuses its cached copy:
WSDOT snapshots are reused for at most 60 seconds per image URL (less when `max-age` is shorter, never for `no-cache`),
then revalidated with `If-None-Match` and `If-Modified-Since`. A `no-store` response, a blocked or failed fetch, a
non-image or SVG body, or one over 2 MB is unavailable and remembered for 60 seconds. Downloads have a 10-second deadline,
at most four run at once, and the shared cache holds about 32 MB. Capture time is the snapshot's `Last-Modified`, never the
RSS `updated` stamp; the pane marks a snapshot stale after 10 minutes or when the capture time is unknown. Each card shows
the provider's `TrafficImageCredit`, linking to WSDOT's camera page, and only snapshots, never video.

`TayOs.Weather` owns `weather.places` and `weather.preferences`, with its own
`weather.__ef_migrations_weather` history.
The host adapts the module's contracts to Weather pane inputs in `WeatherPaneSource`. The forecast
feature's credit travels on the pane's report and is shown in the Weather pane's **Data sources**
block, alongside any alerts, radar and place search sources in use. The Today card and the Paper
show the forecast without carrying the credit. See [weather place links](#weather-place-links) for binding and reads.

The Weather pane shows one tab per saved place, starting with the default and remembering the last
place viewed in the browser. Active alerts come first, then current conditions, the forecast and
radar, in one column at every width. Its single **Refresh** action queues one owner-scoped
`RefreshWeather` job (`WeatherReadings.cs`, lane `:weather`, coalescing same-kind requests) that reads
every saved place's forecast, alerts and radar. The module's `LatestWeatherLink` (order 100) wraps each
place's features to record the latest successful read or failure per owner and place in memory, and
binds `ILatestWeatherFeature`. The job publishes `WeatherChangeTopics.Readings` after each place, and
the pane and the Today card read those readings through `ReadLatestAsync` before any live read.
Settings → Weather places offers search only when an owner has enabled a registered place-search
provider. A save sets the new place as the default if there is no default, in the same owner-locked
write. It requests the same refresh job, which coalesces with any active refresh. The job checks once
for places saved during its initial pass and reads those too. Until readings
arrive, the Weather pane and Today distinguish a pending forecast from a completed read with no temperature.
A radar reading is served for an hour at most, since its image URLs expire with the provider's frame cache. Readings don't
survive a restart; the pane then reads live as before.
`WeatherRadarView` loops the cached frames itself on the injected `TimeProvider`, with the frame time overlaid on the map and
a short hold on the latest frame. Its `weather/radar.js` module reports reduced-motion preference, which starts it paused,
and stops the loop while the card is off screen or the tab is hidden.

`TayOs.Today` owns `today.paper_schedules`, with its own `today.__ef_migrations_today` history.
Curated editions stay in job results. The paper learns which calendar accounts lack read access through
Core's `IConnectedAccountAccessGaps`, which the host supplies because it owns provider configuration.

### Feed sources and RSS state

See [feed hosts and keyed entries](#feed-hosts-and-keyed-entries) for binding, previews and reads.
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

### Feed source helpers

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

The Settings News section lists the registered helpers generically and shows nothing extra when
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

## Sign-in and ownership

Sign-in uses OpenID Connect (authorization code with PKCE) and is configured only through the
`TAYOS_OIDC_AUTHORITY`, `TAYOS_OIDC_ISSUER`, `TAYOS_OIDC_CLIENT_ID` and `TAYOS_OIDC_CLIENT_SECRET`
environment variables. Both URLs must use HTTPS. The validated issuer and subject map to a local
owner; all dashboard data, jobs and Blazor circuits are scoped to that owner. Email is display
metadata only.

Outside Development, the app also requires `DataProtection__CertificatePath` (and usually
`DataProtection__CertificatePassword`) to encrypt the Data Protection key ring stored in PostgreSQL.

## Feature hosts and feature chains

### Provider feature API quick reference

- **Implement a link.** In [`TayOs.Core`](src/TayOs.Core/Services/FeatureContext.cs),
  `IFeatureProvider<in TContext>` defines `ValueTask AddFeaturesAsync(TContext context, Func<ValueTask> next, CancellationToken ct)`.
  `IFeatureContext<out THost>` exposes `Host`, the owning scope's `Services`, and
  `RegisterForDispose(IAsyncDisposable resource)`.
- **Register it.** In [`TayOs.Plugins`](src/TayOs.Plugins/FeatureChain.cs), call
  `tayOs.AddFeatureProvider<TContext, TProvider>(order: 0)` on the
  [`ITayOsBuilder`](src/TayOs.Plugins/TayOsBuilder.cs) from your `Add<Provider>()` extension.
  Make the link internal; registration makes it a singleton. Stand aside if the host doesn't apply
  and call `next()` once on both the applicable and inapplicable paths. See [ordering and lifetime](#ordering-and-lifetime).
- **Publish and read by type.** The [`IFeatureHost`](src/TayOs.Core/Services/ConnectedAccounts.cs) exposes
  `Features`. Publish ordinary features with `context.Host.Features.Set<T>(feature)` and read them with
  `host.Features.Get<T>()` (`null` if absent). Use the grant-aware account binding below for
  provider account capabilities. **Feature presence is not authorization:** check the grant,
  revision and required approval when committing a write.
- **Check opt-in at dispatch.** Call [`user.Providers.RequireEnabledAsync(registration, ct)`](src/TayOs.Core/Services/IntegrationProviders.cs)
  immediately before dispatching to a provider, even from a previously bound feature. This makes
  Settings changes take effect without rebinding. See [Open-Meteo's forecast feature](src/Providers/TayOs.Provider.OpenMeteo/OpenMeteoProvider.cs)
  and [registering integrations](#registering-integrations).

| Core context → host | Binding and lookup | Working example |
| --- | --- | --- |
| [`IUserFeatureContext`](src/TayOs.Core/Services/ITayOsUser.cs) → `ITayOsUser` | Publish owner-bound features on `Host.Features`; use `Watch(ChangeTopic)` to include an owner topic in the user's change token. | [News user link](src/TayOs.News/UserFeedsLink.cs) and [registration](src/TayOs.News/FeedSourceBinder.cs) |
| [`IAccountFeatureContext`](src/TayOs.Core/Accounts/AccountProviders.cs) → [`IConnectedAccount`](src/TayOs.Core/Services/ConnectedAccounts.cs) | Match your exact row with `ProviderRow<TRow>()`, then use `Bind<T>(create)` to publish only when allowed and the factory returns a feature. Map each capability with [`AddAccountScopes` or `AddCredentialAccountAccess`](src/TayOs.Plugins/TayOsBuilder.cs). A decorator can use `Deny<T>()` to remove a bound feature and record the denial for `account.IsNotAllowed<T>()`. | [Google binding](src/Providers/TayOs.Provider.Google/GoogleAccountProvider.cs) and [OAuth scopes](src/Providers/TayOs.Provider.Google/GoogleExtensions.cs); [CalDAV binding](src/Providers/TayOs.Provider.CalDav/CalDavAccountProvider.cs) and [credential access](src/Providers/TayOs.Provider.CalDav/CalDavExtensions.cs) |
| [`IFeedFeatureContext`](src/TayOs.Core/Feeds/FeedSources.cs) → `IFeedSource` | Publish features only for supported kinds and when any required credential is present. Fetch through the host-provided `FetchAsync(FeedValidators? validators, CancellationToken ct)` to preserve its SSRF and credential checks. When `IsPreview` is true, do not read or write stored provider state. | [RSS/OPML binding](src/Providers/TayOs.Provider.Rss/RssFeedProvider.cs) and [registration](src/Providers/TayOs.Provider.Rss/RssExtensions.cs) |
| [`IWeatherPlaceFeatureContext`](src/TayOs.Core/Weather/WeatherProviders.cs) → `IWeatherPlace` | Use `Host.Latitude` and `Host.Longitude` to publish features only where supported. Look up capabilities on the place's `Features`. | [NOAA radar and alert links](src/Providers/TayOs.Provider.Noaa/NoaaPlaceLinks.cs) and [registration](src/Providers/TayOs.Provider.Noaa/NoaaExtensions.cs) |

**Host infrastructure, not provider authoring:** Host creators use
[`IFeatureChain<TContext>.AddFeaturesAsync(context, ct)`](src/TayOs.Plugins/FeatureChain.cs) before
handing out the host. `AddFeaturePolicy<TContext, TProvider>()` in the same file is for host-owned
invariants such as the [account grant filter](src/os-web/Services/ConnectedAccountResolver.cs).

### Ordering and lifetime

The host exposes its `Features` and `ChangeToken`, not its setup context. Account grants and token
sources and feed credentials stay in their contexts; features capture only what they need.

Each host gets one fixed context:

| Context | Host | Additional read-only setup |
| --- | --- | --- |
| `IUserFeatureContext` | `ITayOsUser` | `Watch(ChangeTopic)` |
| `IAccountFeatureContext` | `IConnectedAccount` | `Access`, `Revision`, `Tokens`, `Http`, `IsCurrentClient`, `Allows(Type)`, `ProviderRow<TRow>()` |
| `IFeedFeatureContext` | `IFeedSource` | `User`, `OwnerId`, `IsPreview`, `CredentialRevision`, `CredentialRequired`, `Credential`, `FetchAsync` |
| `IWeatherPlaceFeatureContext` | `IWeatherPlace` | `User`, `OwnerId` |

Register an internal link from its owning module or provider's `Add<Area>()` or
`Add<Provider>()` extension: `tayOs.AddFeatureProvider<TContext, TProvider>(order: 0)`.
Provider links decide whether the host applies to them; shared code does not branch on
provider, module or feature IDs. Links are singletons: don't keep per-host state on the link or
inject scoped dependencies into it. Resolve scoped dependencies from `context.Services`.
Compatible base-context links also run, including links for `IFeatureContext<IFeatureHost>`.
Links run in ascending order, preserving registration order for ties. The first registration
of a context/provider pair wins. At order `0` the owner binds before calling `next()`. A positive-order
decorator reads the earlier feature with `Features.Get<T>()`, wraps, replaces or removes it, then
calls `next()`. A negative-order wrapper can act before and after `await next()` to wrap the
remaining links. Call `next()` once even when the link doesn't apply, and don't store it.
Host-owned invariant policies use `AddFeaturePolicy<TContext, TProvider>()` to wrap even the
outermost ordinary links. Feature hosts keep writable collections; read-only provider metadata
is not a feature host.

Create a host's feature collection with the scope's
[`FeatureHostLifetime.CreateFeatures()`](src/TayOs.Core/Services/FeatureHostLifetime.cs).
Links transfer ownership of resources created for that host with `context.RegisterForDispose(resource)`;
don't register DI-owned services or share the host's feature collection with a different host.
Resources are released in reverse registration order on failed binding, keyed replacement or removal,
or at scope disposal for hosts still alive. Disposal errors are logged without skipping other resources.

`AddKeyed<T>(key, item)` adds an entry by feature type and ordinal string key and rejects
duplicates. Use `TryAddKeyed<T>` to leave an existing entry alone, `RemoveKeyed<T>` to remove
one, `GetKeyed<T>` to look one up (null if missing), and `GetAll<T>()` for an insertion-order
snapshot. `SetKeyed<T>` replaces an entry without moving it. Different types may use the same key.
Removing and re-adding puts the entry last. Prefer `SetKeyedAsync<T>` and `RemoveKeyedAsync<T>`
in asynchronous host code so resource disposal can be awaited without blocking. Expose typed accessors and refresh the owning entries,
not the entire user, when their change tokens invalidate a read.

### User scopes

`TayOsUsers.OpenAsync` runs the user chain (`TayOsUserHost` in `TayOs.Data`) for requests,
interactive circuits and job handlers. The owner-bound `IUserData` and `IUserChanges` features are
set before the first link runs. DI supplies owner-independent dependencies only; user links
construct user-bound features from `context.Host`. User links can resolve optional dependencies only
when needed. In particular, the account link doesn't resolve the binder or its OAuth settings if
there are no readable grants, and weather places aren't loaded until a place read.

### Account hosts and keyed entries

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

#### Server credential accounts

Implement `ICredentialAccountProvider` and register it with
`AddCredentialAccountProvider<TProvider, TRow>(kind, fields)`. The Settings Accounts forms render
the declared fields and send their values in an antiforgery-protected POST. Declare an address as
a secret field if even its URL is sensitive. `Validate` returns an address and optional HTTP
Authorization header; `VerifyAsync` must check the selected access with a successful read using
the supplied client before returning a stable, non-secret identity and safe default display name. Don't include input or
upstream response text in errors. The host displays only the normalized server origin. A field's
optional `Help` text is shown with it, so a provider can explain, for example, that its server needs an
app-specific password without the shared form naming a vendor.

Derive the provider's internal row from `CredentialAccountRow` and use `ProviderAccountRow.Configure`
in that provider's schema. `ProviderAccountStore<TRow>` protects the entire address and credential
under the owner, provider and account identity. Renewal resets the reconnect marker and advances
the same grant revision that jobs check. Register each feature with `AddCredentialAccountAccess`
and bind it from `context.Http`, not `context.Tokens`. That client uses public HTTPS, pins the dial
to an approved address, keeps authentication on the account's origin (including on checked
redirects, which it follows for GET, HEAD and WebDAV PROPFIND), and bounds response size and request time. A 401 marks that revision for a credential
update and raises `ReconnectRequired`; it does not remove the connection. A 403 is returned to the
provider to interpret because it can mean valid credentials lack access to just one resource.

### Feed hosts and keyed entries

News binds followed `IFeedSource` hosts and adds them to the user by ID. Read them with
`user.Feeds` or `user.Feed(id)` (null if not followed). In long-lived scopes, use
`await user.ReadFeedsAsync(ct)` or `await user.ReadFeedAsync(id, ct)`: the `IUserFeedRefresh`
adapter reconciles feed entries after `ChangeTopic.FeedSources` fires.

An order-zero link such as `RssFeedProvider` binds only the kinds it reads (`IFeedEntriesFeature`
for feeds, `IFeedListFeature` for OPML lists) and stands aside if a required credential is missing.
Use `context.FetchAsync` to preserve SSRF, credential and login-page checks. The chain also
binds previews for URL validation and uploaded OPML (`IsPreview` is true, `Id` is empty);
previews aren't keyed entries and must not read or write stored provider state. News's read policy
awaits `next()`, then adds `PausedFeedSource` or `FeedSignInRequired` as appropriate and removes
read features, so a decorator or wrapper cannot make those sources readable.

### Weather place links

The Weather Overview lists all saved places and maps their latest recorded temperatures and alerts
without a separate refresh or a map service. Its [bundled world outline](src/TayOs.Panes/wwwroot/weather/world-outline.svg)
comes from [Natural Earth 1:110m Land, v5.1.2](https://github.com/nvkelso/natural-earth-vector/blob/v5.1.2/geojson/ne_110m_land.geojson)
([public domain](https://www.naturalearthdata.com/about/terms-of-use/)). The SVG uses the equirectangular
projection (`longitude + 180`, `90 - latitude`) with coordinates rounded to 0.1 degrees. Places whose pins would overlap
on a phone share one cluster pin, which expands into a list of those places below the map.

Each saved weather place is an `IWeatherPlace` host (`Id`, `Name`, `Latitude` and `Longitude`) built by
the `IWeatherPlaceFeatureContext` chain, whose `OwnerId` is the owner who saved it. The Weather module's
`IUserFeatureContext` owner link creates the user's store with `ActivatorUtilities`, opening contexts through
`user.Data`, and adds it as `user.SavedWeatherPlaces`, with `user.DailyWeather` and `IUserWeatherPlaces`, read as
`user.WeatherPlaces`. Places load on its first `ListAsync` or `GetAsync`, not when the user opens, so requests, jobs
and hosts that never read weather don't query the weather store. Each place is then added to the user's features with
`AddKeyed(id, place)`, in list order. The store publishes an owner change when a place is saved, renamed, removed or
made the default; the places' `ChangeToken`, watched through `user.Changes`, fires and the next read rebuilds them
all. Replacing a place releases the resources its links registered, and disposing the user releases the rest.

`TayOs.Provider.OpenMeteo` binds `IForecastFeature`, which carries its `WeatherCredit`, everywhere.
`TayOs.Provider.Noaa` binds `IRadarFeature` and
`IAlertFeature` only inside NOAA/NWS coverage. Coverage is the provider's own check on the coordinates
and makes no network call; a covered point the service rejects still reads as not covered. Readers
treat a missing radar or alert feature as not covered and a missing forecast as unavailable. A module
can override a provider with a positive-order link; the Weather module's `LatestWeatherLink` at order
100 records reads this way. Place search isn't tied to a place, so it
stays a module service, `IWeatherPlaceSearch`.

### Worked examples

**Provider link.** In [OpenMeteoProvider.cs](src/Providers/TayOs.Provider.OpenMeteo/OpenMeteoProvider.cs),
the internal `OpenMeteoForecastLink` implements `IFeatureProvider<IWeatherPlaceFeatureContext>`.
It uses the injected provider, the user's provider choices and the host's coordinates without
retaining the context:

```csharp
public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
{
    var place = context.Host;
    place.Features.Set<IForecastFeature>(new Forecast(provider, context.User.Providers, place.Latitude, place.Longitude));
    return next();
}
```

Register it from `AddOpenMeteo()` with
`builder.AddFeatureProvider<IWeatherPlaceFeatureContext, OpenMeteoForecastLink>()`.

**Override link.** A Weather module decorator implements the same context contract. Register
`builder.AddFeatureProvider<IWeatherPlaceFeatureContext, ForecastDecorator>(order: 10)` from
the owning `Add<Area>()`. In `AddFeaturesAsync`, wrap only an existing forecast:

```csharp
var features = context.Host.Features;
if (features.Get<IForecastFeature>() is { } forecast)
    features.Set<IForecastFeature>(new DecoratedForecast(forecast));
return next();
```

`DecoratedForecast` implements `IForecastFeature`, forwarding attribution and cancellation to the
wrapped feature. To deny an account feature instead, use `context.Deny<T>()` in an account link
to remove it and record the denial for `account.IsNotAllowed<T>()`.

**New host.** For a new per-entity capability, follow the saved-place implementation end to end:
declare `IWeatherPlace : IFeatureHost` and `IWeatherPlaceFeatureContext :
IFeatureContext<IWeatherPlace>` in Core. In the owning module, define the host and its context:

```csharp
private sealed record WeatherPlace(long Id, string Name, double Latitude, double Longitude,
    IFeatureCollection Features, IChangeToken ChangeToken) : IWeatherPlace;

private sealed record Context(IWeatherPlace Host, IServiceProvider Services, ITayOsUser User) : IWeatherPlaceFeatureContext;
```

In [UserWeatherPlaces.cs](src/TayOs.Weather/UserWeatherPlaces.cs), watch for owner changes before reading saved rows.
Construct each host with `FeatureHostLifetime.CreateFeatures()` and that change token. If a chain is registered, await
`chain.AddFeaturesAsync(new Context(host, services, user), ct)` with the owning scope's services and opened user before
publishing the host. Publish the completed places as keyed entries on `user.Features`.
To add another host, repeat that pattern with the new entity's own typed context, owner-scoped
store and change lifetime.

Test a link with a fake context, a fresh `FeatureCollection` and a real test DI scope. Seed
the earlier feature when testing an override. For behavior that depends on multiple links,
register them on a test `ITayOsBuilder`, run the chain, and assert the resulting features.
Cover missing or inapplicable features and use fake grants, tokens and HTTP dependencies;
do not use a real mailbox.

See the [feature-chains skill](.agents/skills/feature-chains/SKILL.md) for file and test checklists.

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
`IConnectedAccountRevisions.BindAsync(alias, revision, ct)` instead of the scope's entry. It reads
the matching stored grant, then passes it to `IConnectedAccountBinder` without another grant query.
It reports a changed revision separately from a missing grant or unavailable provider. The scope and
job paths both use the same account chain and its scope filter.

Read a feature with
`account.Inbox`, `account.Conversations`, `account.MessageLink`, `account.Calendar`,
`account.CalendarWrites` or `account.Cleanup`, which return null when the account doesn't have it,
and `account.Features.Get<T>()` for others. Use `GetRequiredFeature<T>()` only where a missing
feature is a bug. Where it's expected, check for null and explain the failure from the state that
decides it. For example, `CalendarChangeJobHandler` asks the owner to add calendar write access when a component
registered calendar write scopes that the grant doesn't allow, and otherwise reports that the
provider's calendars can't be changed. A feature's presence is a snapshot, not an authorization
check: keep the commit-time checks, such as the Mail module's check of the grant revision, write access and confirmed preview before a move.

In **Settings → Accounts**, **Add account** opens the inline provider and access chooser at `/settings/accounts/add`, the
same destination as **Connect an account** on Today. A feature pane can contribute typed read-access
guidance through `IPaneView.AccountSetup` and link to it with `AccountSetupLinks` using its pane ID.
Contextual setup lists only configured providers that support the read access, suggests only that
access for a new connection, and offers eligible existing accounts' **Change access** separately.
The optional return path must match a registered dashboard route; Cancel otherwise returns to Accounts.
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
exchange and user info read, and `DelegatedTokenRefresher` refreshes tokens from the same record. Only
the host uses the ASP.NET Core OAuth types. The host enables each account provider only when its OAuth
settings and the callback origin are valid.
Messages take their names from the account's `AccountProviderKind`: `Label` for the account,
`CalendarLabel` for its calendar and `Service` for the company behind its APIs. Don't branch on the
provider ID.

### Adding a provider assembly

Use the [provider feature API quick reference](#provider-feature-api-quick-reference) to choose and
register a link for your host.

Create the provider as a class library referencing `TayOs.Core` and `TayOs.Plugins`
(plus any necessary provider SDK packages). Put it in `src/Providers/` and name it `TayOs.Provider.<Source>` when it serves one module,
or `TayOs.Provider.<Vendor>` when it serves several modules through a connected account; see
[assembly layering](#assembly-layering). It implements contracts from Core, never from its module. Do not reference the web host, other providers or the
ASP.NET Core framework, and do not add friend assemblies. Keep implementation types internal;
only the `ITayOsBuilder` extension class and any public options should be exposed.

Implement `IAccountProvider` and an internal `IFeatureProvider<IAccountFeatureContext>` link for a
connected account, or an internal `IFeatureProvider<IFeedFeatureContext>` link for a feed source (see
[feed sources and RSS state](#feed-sources-and-rss-state)). Bind Core feature contracts for the
capabilities the source and its grant allow. An account provider
returns `AccountProviderRegistration` data if it uses OAuth (which `os-web` alone runs);
otherwise see [server credential accounts](#server-credential-accounts). For plugin-owned persistence,
implement and register an `IDbModelBuilderPlugin` as described in [database model plugins](#database-model-plugins).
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
   or circuit binds its owner (see [Current user and persistence](#current-user-and-persistence)). Add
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
2. Register the feature's consent requirements with `AddAccountScopes(provider, access, scopes, typeof(TFeature))`.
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

## Container image

Build the web image locally with the .NET SDK and a running Docker daemon:

```bash
dotnet publish src/os-web/os-web.csproj -c Release -t:PublishContainer \
  --os linux --no-self-contained -p:UseAppHost=false \
  -p:LocalRegistry=Docker -p:ContainerImageTag=local
```

To try it in the full stack, set `TAYLOR_OS_IMAGE=taylor-os:local` in `deploy/.env` and follow the
README setup. For a machine without public DNS, add a test-only `{ local_certs }` global block to
`deploy/Caddyfile`, and configure local DNS or hosts entries for both test hosts. Caddy keeps its
local CA in the `caddy-data` volume, which is **not mounted into Taylor OS**. After Caddy starts and
issues its certificates, copy the root certificate from the `deploy/` directory:

```bash
docker compose cp caddy:/data/caddy/pki/authorities/local/root.crt ./secrets/caddy-root.crt
```

Create an untracked `deploy/compose.override.yaml` so Docker Compose mounts that certificate into
the app and .NET trusts it:

```yaml
services:
  taylor-os:
    environment:
      SSL_CERT_FILE: /certs/caddy-root.crt
    volumes:
      - ./secrets/caddy-root.crt:/certs/caddy-root.crt:ro
```

Then recreate Taylor OS with `docker compose up -d taylor-os`. The override file is ignored by git.

The image is framework-dependent on `mcr.microsoft.com/dotnet/aspnet:11.0`, runs as the non-root
`app` user and listens on HTTP port 8080. The SDK restores with the Razor source files present,
so it can detect and restore the Blazor client assets before publishing.

### Publishing

The [Container workflow](.github/workflows/container.yml) builds the image and verifies that it
contains the Blazor client script and its static asset endpoint. Pull requests don't push images.
On pushes to `main` it publishes
`ghcr.io/twsouthwick/taylor-os:latest` and a `sha-<commit>` tag. Pushing a `v1.2.3` tag also
publishes `1.2.3` and `1.2`.

The package is created private on first publish. To let others pull without signing in, change its
visibility in the package settings on GitHub.

### Hosted container platforms

The AppHost describes how the web project references PostgreSQL (`taylordb`) and Redis (`cache`).
Development Authelia is a run-mode resource, not a production dependency
provisioned by the image. The repository ships a Compose stack, not a ready-made
Kubernetes or managed-cloud deployment. For an existing container platform, run the published web
image and supply the equivalent runtime configuration:

- Provide persistent PostgreSQL with pgvector and `ConnectionStrings__taylordb`. Redis is
  optional via `ConnectionStrings__cache`.
- Mount the Data Protection certificate and supply its settings from your secret store. The
  application stores its encrypted key ring in PostgreSQL.
- Configure an HTTPS ingress that supports Blazor WebSockets and a trusted OIDC provider with
  the exact external `/signin-oidc` callback. Follow the [proxy requirements](README.md#use-your-own-reverse-proxy-or-sign-in-provider)
  and keep port 8080 private behind ingress.
- Supply optional credentials only for integrations you enable. Follow the
  [operations guide](deploy/OPERATIONS.md) for configuration, migration and backup procedures.

Taylor OS doesn't sign in to News publishers.

### Self-hosting stack

`deploy/compose.yaml` runs Caddy, Authelia 4.39, PostgreSQL 18, Redis 8 and the app. Operators'
guidance for a shared server (provider matrix, secret rotation, onboarding, retention, recovery,
reviewed migrations, monitoring and networking) is in [deploy/OPERATIONS.md](deploy/OPERATIONS.md).
Notes for changing it:

- Caddy has a network alias for `AUTH_HOST` so the app reaches Authelia's public HTTPS URL inside the
  Docker network, with a certificate it already trusts.
- `ASPNETCORE_FORWARDEDHEADERS_ENABLED` trusts forwarded headers from any source. It's safe only
  because the app port isn't published.
- `deploy/authelia/configuration.yml` uses Authelia's template filter. Don't write paired braces in
  its comments; Authelia will try to evaluate them.
- Authelia stores only a PBKDF2 hash of the OIDC client secret. `init-secrets.sh` generates the
  plain value into `.env` for the app and the hash into `secrets/`.
- Pin image versions. Bump the Authelia version in `compose.yaml`, `init-secrets.sh`, the README and
  `src/TayOs.AppHost/AutheliaHostingExtensions.cs` together.
- `init-secrets.sh` writes `secrets/redis-users.acl` from `REDIS_PASSWORD` on every run (only the
  password's SHA-256 hash). StackExchange.Redis needs the `__Booksleeve_MasterChanged` channel; if
  you tighten the ACL, keep HSET/HMGET/EXPIRE/UNLINK on `tayos:*` keys working.
- Optional providers are passed through from `.env` with blank defaults; the app treats a blank
  value as unset. When adding a provider setting, add it to `compose.yaml`, `.env.example` and the
  provider matrix in `OPERATIONS.md` together.
