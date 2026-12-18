# Developing Taylor OS

For installing and running Taylor OS, see [README.md](README.md).

## Repository layout

| Path | What it is |
|---|---|
| `src/os-web` | The Blazor Server host (`TayOs.dll`): routes, dashboard shell, authentication and authorization, production DI and hosted worker activation. RSS, Graph, Redis/HybridCache, and Copilot/AIAgent providers and adapters live here. |
| `src/TayOs.Core` | Shared dashboard contracts (`TayOs.Core.dll`): job kinds, work-item requests and progress, calendar snapshots and the seven-day `CalendarAgenda`, and narrow interfaces such as `IAgentOrchestratorService`. It must not reference EF Core, ASP.NET Core, provider SDKs or host configuration. |
| `src/TayOs.Data` | PostgreSQL, EF migrations, owner-scoped stores, durable queue and persistence protection. May reference Core, not the dashboard or AppHost. |
| `src/TayOs.Panes` | Shared Blazor pane composition and fakeable pane inputs. References Core only; the web host registers concrete panes and supplies production inputs. |
| `src/TayOs.Panes.Overview` | The Overview pane (component, descriptor and scoped styles) as a Razor Class Library. A build check allows only Core and `TayOs.Panes` project references and no packages. |
| `src/TayOs.Panes/Workstreams` | The Workstreams pane (components, descriptor and scoped styles) in the `TayOs.Panes` Razor Class Library under the `TayOs.Components.Panes.Workstreams` namespace. It renders job progress and raises cancel and retry through the shared pane context; job execution and persistence stay in the host and `TayOs.Data`. |
| `src/TayOs.Panes.Accounts` | The Accounts pane (component, descriptor and scoped styles) as a Razor Class Library. It uses `IAccountsPaneSource` for owner-scoped records and form destinations. The web host owns OAuth, provider configuration, and the antiforgery-protected POST endpoints. The pane build allows only Core, `TayOs.Panes`, and the ASP.NET Core shared framework. |
| `src/TayOs.Panes.Mail` | The Mail pane (component, descriptor and scoped styles) as a Razor Class Library. It reads and marks the saved Inbox through `IMailPaneInbox`, loads and changes the explicit mailbox selection through `IMailboxSelection`, and queues owner-scoped jobs through Core's `IAgentOrchestratorService`. Inbox queries, mailbox tools, provider sync and job execution stay in the host and `TayOs.Data`. The same build check as Accounts applies. |
| `src/TayOs.Panes/News` | The News pane (component, descriptor and scoped styles), colocated in the `TayOs.Panes` Razor Class Library under the `TayOs.Components.Panes.News` namespace. It lists, adds, imports, edits and removes owner-scoped subscriptions and reads the saved digest through `INewsSubscriptionStore`, and queues the owner's feed refresh through Core's `IAgentOrchestratorService`. Feed validation and fetching (`PublicHttpFetcher` and its SSRF policy), article reading, the refresh job and scheduler, and persistence stay in the host and `TayOs.Data`. The `TayOs.Panes` build check (Core and the ASP.NET Core shared framework only) applies. |
| `src/TayOs.Panes/Messages` | The Messages pane (component, descriptor and scoped styles), colocated in the `TayOs.Panes` Razor Class Library under the `TayOs.Components.Panes.Messages` namespace. It lists the owner's recent conversations (source, subject, participant and message counts, latest activity and Needs you) with each connection's last Inbox sync through `IMessagesPaneSource`, which carries no message text. The host adapter reads Core's `IMessageThreadSource` and the Inbox sync state; the pane generates no content. The `TayOs.Panes` build check (Core and the ASP.NET Core shared framework only) applies. |
| `src/TayOs.Panes.Today` | The Today pane (component, descriptor, scoped styles and its `today.js` time-zone module) as a Razor Class Library. It reads and changes owner-scoped calendar inclusion through `ICalendarPaneSource`, reads and marks Needs you mail through `ITodayPaneInbox`, builds the agenda, conflicts and free time with Core's `CalendarAgenda`, and queues calendar and Inbox refreshes through Core's `IAgentOrchestratorService`. Outlook and Inbox sync, persistence and job execution stay in the host and `TayOs.Data`. The same build check as Accounts applies. |
| `src/TayOs.NewsBrowser` | The separate publisher sign-in worker. It opens isolated Playwright browser windows, routes every request through `BrowserRequestPolicy` and its own hardened HTTP client, and returns the publisher's cookies to the web host, which encrypts and stores them. A build check allows only the Core project reference. See [its README](src/TayOs.NewsBrowser/README.md). |
| `src/TayOs.AppHost` | Aspire composition root: starts the web app, PostgreSQL, Redis and development Authelia, plus the News sign-in worker for local runs, and passes resource references and connection settings to the host. |
| `tests/os-web.Tests` | Host composition (including tab order), sign-in and startup migrations, host-owned providers, and durable job and pane-input wiring. See [its README](tests/os-web.Tests/README.md). Extension tests stay next to the extension. |
| `tests/TayOs.Core.Tests` | Plain unit tests for `src/TayOs.Core` (contract rules, persisted enum and JSON shapes, dependency boundary). It references only Core, so it needs no Aspire, database or web host. |
| `tests/TayOs.Data.Tests` | Database-free persistence unit tests. No Aspire, web host or container runtime. |
| `tests/TayOs.Panes.Tests` | Database-free composition and rendering tests using synthetic pane descriptors and inputs, plus the pane namespace boundary test. It scans `TayOs.Panes` and every pane library (signatures, attributes and resolved IL, including generated Razor code) and fails, naming the source and target types, when one concrete pane namespace uses another. The root `TayOs.Components.Panes` namespace and other non-pane namespaces such as `Layout` are shared. |
| `tests/TayOs.Panes.Overview.Tests` | bUnit tests that render the Overview pane from synthetic work items. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Tests/Workstreams` | bUnit tests that render the Workstreams pane from synthetic job states and fake cancel and retry callbacks. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Accounts.Tests` | bUnit tests for connected and disconnected states, account actions, and antiforgery form fields using fake pane inputs. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Mail.Tests` | bUnit tests for Inbox groups and filters, mark handled, mailbox selection and job queueing using fake pane inputs. No Aspire, database, credentials or mailbox account. |
| `tests/TayOs.Panes.Tests/News` | bUnit tests for subscriptions and the digest, feed refresh, adding feeds, OPML preview and import, edit conflicts and removal using fake pane inputs. No Aspire, database, network requests or credentials. |
| `tests/TayOs.Panes.Tests/Messages` | bUnit tests for the thread list and its order, sync freshness, and the no-account, reconnect-needed, no-recent-conversations and load-failure states using fake pane inputs and `FakeTimeProvider`. No Aspire, database, credentials or mailbox account. |
| `tests/TayOs.Panes.Today.Tests` | bUnit tests for the agenda, conflicts and free time, calendar inclusion, Needs you and mark handled, refresh queueing and active jobs using fake pane inputs. No Aspire, database, Outlook or mailbox account, or network requests. |
| `tests/TayOs.NewsBrowser.Tests` | Unit tests for the sign-in worker's request policy, upstream client, windows and keyed endpoints, plus one `Integration` test that drives headless Chromium against a synthetic publisher (needs `playwright.ps1 install chromium`). |
| `tests/TayOs.Data.IntegrationTests` | PostgreSQL tests for migrations, owner isolation, persistence and queue leases. |
| `tests/TayOs.Testing.AppHost` | Test-only support library. Both integration suites use its Aspire fixture, which starts only the production AppHost's PostgreSQL resource and creates a database per test. |
| `Dockerfile` | Production image for `src/os-web`. |
| `deploy/` | Self-hosting stack: Docker Compose, Caddy, Authelia and `init-secrets.sh`. |
| `.github/extensions/taylor-os` | Copilot CLI extension (canvas, mailbox tools, workflows). Separate from the dashboard. |
| `.github/workflows` | CI for .NET, the extension and the container image. |

## Dashboard panes

1. Put the component and descriptor in `src/TayOs.Panes.<Pane>` and its tests in `tests/TayOs.Panes.<Pane>.Tests`. Use `PaneComponent` for the shared `Context` and `PaneView<TComponent>` for the descriptor with its stable ID, title and icon. A pane project may reference only Core and `TayOs.Panes`; use shared input interfaces rather than importing another pane, the host or Data.
2. Reference the RCL from `src/os-web/os-web.csproj` and register `.AddPaneView<TPane>()` in [`PaneViewExtensions`](src/os-web/Components/Panes/PaneViewExtensions.cs). Registration order is tab order: Today, Calendar, Overview, Mail, News, Messages, Workstreams, Accounts. No route or `Home.razor` changes are needed.
3. Implement production input adapters in `src/os-web/Components/Panes/<Pane>/<Pane>PaneInputs.cs` and call the pane's `Add<Pane>PaneInputs()` extension alongside its descriptor in [`PaneViewExtensions.cs`](src/os-web/Components/Panes/PaneViewExtensions.cs). Keep owner IDs explicit, queue jobs through Core's `IAgentOrchestratorService`, and register host-owned handlers and hosted services in `os-web`. For a new RCL, also add the project to `taylor-os.slnx`, the production `Dockerfile` and the container workflow's path filter, and add it as a project reference of `tests/TayOs.Panes.Tests` and its name to the pane list in `PaneNamespaceBoundaryTests`.

### Pane layout components

Build pane UIs from the shared components in `src/TayOs.Panes/Layout` (namespace `TayOs.Components.Panes.Layout`), so every pane looks and behaves the same:

| Component | Use |
|---|---|
| `PaneLayout` | Shell with `CommandBar`, `Rail`, main content and `Detail` slots. The detail pane stacks below the main content under 64rem, and the rail stacks above it under 48rem. |
| `PaneCommandBar` | `role="toolbar"` header with a title, an optional badge, filters (child content) and `Actions`. |
| `PaneRail`, `PaneRailSection`, `PaneRailItem` | Navigation between views or filters, with `aria-current`, counts and an optional footer. |
| `PaneDetail` | Detail or reading pane for the selected item, with a placeholder when nothing is selected and an actions toolbar. |
| `PaneState` | Empty, loading, notice and error messages with the right ARIA role, a `data-state` value and an optional retry action. |
| `CopilotOutput` | Container that marks content as generated by Copilot. |
| `StatusChip`, `StatusTones` | Status pills, plus one tone per job status. |

Keep components small and single-purpose. The pane component composes the layout and owns state. Presentational child components (rows, lists and details) take only parameters and `EventCallback`s. Put data loading and view logic in injected services or plain state classes, not in large `@code` blocks. Use CSS isolation per component and `Virtualize` for long lists. Cover each component's structure with bUnit tests.

`TayOs.Panes` ships the scoped CSS of the layout components and of the panes colocated in its folders (Messages, News and Workstreams). Pane libraries such as `TayOs.Panes.Overview`, `TayOs.Panes.Accounts`, `TayOs.Panes.Mail` and `TayOs.Panes.Today` ship their scoped CSS as static
web assets, which the host's `TayOs.styles.css` bundle imports from `_content/`. The host still serves
`TayOs.styles.css` (including the dashboard shell styles), and [`App.razor`](src/os-web/Components/App.razor) loads it alongside the host's `theme.js` and `themes.css`. The Today pane's `today.js` module is an RCL static web asset served at `_content/TayOs.Panes.Today/today.js`.

## Dashboard themes

The web app uses standard CSS: `src/os-web/wwwroot/themes.css` defines semantic color tokens
such as `--surface`, `--text`, and `--accent`. Shared form controls live in `app.css`;
Blazor's isolated styles handle component layout and consume the same tokens.
Keep literal palette colors out of pane styles. To add a theme, add a `:root[data-theme="..."]`
rule in `themes.css` and a matching picker entry in `theme.js`. Set `color-scheme` for native
form controls and check text, controls, and focus contrast on every surface.

## Prerequisites

- .NET 11 SDK. `global.json` selects `11.0.101` or a newer 11.0 feature band.
- [Aspire CLI 17.0.2](https://aspire.dev/get-started/install-cli/) for building and running the AppHost
  and running the .NET tests. The CLI bundle supplies the Aspire dashboard and orchestrator.
- A container runtime for Aspire's PostgreSQL and Redis and the Authelia sign-in test.
- Node.js, for the extension tests.

## Run locally

```bash
aspire start
```

For Visual Studio debugging, select `TayOs.AppHost` and its `https` launch profile. It loads
the AppHost's Development user secrets and opens the Aspire dashboard at `https://localhost:17097`.
Use `aspire start --isolated` in worktrees so they can run alongside the IDE without competing for ports.

Aspire starts PostgreSQL, Redis (`cache`), Authelia and the web app and prints the dashboard URL. Open the **HTTPS**
`os-web` endpoint and sign in as `developer`. Aspire generates the password on first run and saves it
in the AppHost's .NET user secrets. Find `Parameters:authelia-password` with
`dotnet user-secrets list --project src/TayOs.AppHost` (this prints other AppHost secrets too).
Override it with `dotnet user-secrets set "Parameters:authelia-password" "<your-password>" --project src/TayOs.AppHost`
or the `Parameters__authelia-password` environment variable, then restart Aspire.
To replace the default account, configure `Authelia:Users` entries with `Username`,
`DisplayName`, and `Email`. These local accounts share the `authelia-password` parameter.
The Redis container is used only by this AppHost; see
[Shared cache](src/os-web/Data/README.md#shared-cache) for what may be cached.

[`AddTaylorOsWeb`](src/TayOs.AppHost/WebHostingExtensions.cs) wires the dashboard's dependencies,
local sign-in, and optional service settings. With `TaylorOsTestOidc:Enabled`, it adds the
second web client the sign-in integration test uses for wrong-issuer checks, without adding test
resources to normal runs.

Both HTTPS endpoints use the ASP.NET Core development certificate. If the browser does not trust
it, run `dotnet dev-certs https --trust` and restart the browser. Aspire allocates the Authelia
port by default; set `Authelia__Port` to an available port if you need a stable issuer across
runs. This local one-factor account is not part of the production stack. Use `aspire stop` to
stop the local app.

Keep runtime dependencies in the AppHost (`AddDotnetProject`, `AddContainer`, `WithReference`) instead of
hardcoding URLs or connection strings in the app.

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
The PostgreSQL image must include pgvector;
the migration creates its extension and an HNSW index for 1536-dimensional embeddings.
Other dimensions are supported with exact nearest-neighbor search.

## Build and test

```bash
dotnet build taylor-os.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet test taylor-os.slnx --filter 'Category!=Integration'
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'FullyQualifiedName~PaneViewRegistrationTests'
dotnet test tests/TayOs.Panes.Today.Tests/TayOs.Panes.Today.Tests.csproj
dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj
dotnet test taylor-os.slnx --filter 'Database=Postgres'
dotnet publish src/os-web/os-web.csproj -c Release -p:UseAppHost=false
npm test
npm run typecheck
```

In the web publish output, check `wwwroot/TayOs.styles.css` and its `_content/` RCL imports, `wwwroot/theme.js`, `wwwroot/themes.css`, and `wwwroot/_content/TayOs.Panes.Today/today.js`. The Container workflow builds the production image on dashboard pull requests without publishing it.

With any container runtime Aspire supports and a trusted developer certificate
(`dotnet dev-certs https --trust`), the web tests start the AppHost's disposable PostgreSQL,
Redis, and Authelia through Aspire automatically. No connection string or accounts are required.
Without a container runtime the integration tests fail; use `--filter 'Category!=Integration'`
to select the non-integration tests, or run the standalone Core and Data unit projects without Aspire. See
[the web test README](tests/os-web.Tests/README.md).

The EF model and migrations live in `src/TayOs.Data/Persistence`. See the
[database guide](src/os-web/Data/README.md) for schema, upgrade and protection rules.

## Sign-in and ownership

Sign-in uses OpenID Connect (authorization code with PKCE) and is configured only through the
`TAYOS_OIDC_AUTHORITY`, `TAYOS_OIDC_ISSUER`, `TAYOS_OIDC_CLIENT_ID` and `TAYOS_OIDC_CLIENT_SECRET`
environment variables. Both URLs must use HTTPS. The validated issuer and subject map to a local
owner; all dashboard data, jobs and Blazor circuits are scoped to that owner. Email is display
metadata only.

Outside Development, the app also requires `DataProtection__CertificatePath` (and usually
`DataProtection__CertificatePassword`) to encrypt the Data Protection key ring stored in PostgreSQL.

## Container image

Build and run the image locally:

```bash
docker build -t taylor-os:local .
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
`app` user and listens on HTTP port 8080. Keep `Dockerfile` restore inputs (`global.json`,
`nuget.config`, `Directory.Build.*`) in sync with the build.

### Publishing

The [Container workflow](.github/workflows/container.yml) builds the image on pull requests that
touch the app or image inputs, without pushing. On pushes to `main` it publishes
`ghcr.io/twsouthwick/taylor-os:latest` and a `sha-<commit>` tag. Pushing a `v1.2.3` tag also
publishes `1.2.3` and `1.2`.

The package is created private on first publish. To let others pull without signing in, change its
visibility in the package settings on GitHub.

### Self-hosting stack

`deploy/compose.yaml` runs Caddy, Authelia 4.39, PostgreSQL 18, Redis 8 and the app. Notes for changing it:

- Caddy has a network alias for `AUTH_HOST` so the app reaches Authelia's public HTTPS URL inside the
  Docker network, with a certificate it already trusts.
- `ASPNETCORE_FORWARDEDHEADERS_ENABLED` trusts forwarded headers from any source. It's safe only
  because the app port isn't published.
- `deploy/authelia/configuration.yml` uses Authelia's template filter. Don't write paired braces in
  its comments; Authelia will try to evaluate them.
- Authelia stores only a PBKDF2 hash of the OIDC client secret. `init-secrets.sh` generates the
  plain value into `.env` for the app and the hash into `secrets/`.
- Pin image versions. Bump the Authelia version in `compose.yaml`, `init-secrets.sh`, the README and
  `src/TayOs.AppHost/Program.cs` together.
- `init-secrets.sh` writes `secrets/redis-users.acl` from `REDIS_PASSWORD` on every run (only the
  password's SHA-256 hash). StackExchange.Redis needs the `__Booksleeve_MasterChanged` channel; if
  you tighten the ACL, keep HSET/HMGET/EXPIRE/UNLINK on `tayos:*` keys working.
