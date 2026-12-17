# Developing Taylor OS

For installing and running Taylor OS, see [README.md](README.md).

## Repository layout

| Path | What it is |
|---|---|
| `src/os-web` | The Blazor Server dashboard (`TayOs.dll`). |
| `src/TayOs.Core` | Shared dashboard contracts (`TayOs.Core.dll`): job kinds, work-item requests and progress, calendar snapshots and the seven-day `CalendarAgenda`, and narrow interfaces such as `IAgentOrchestratorService`. It must not reference EF Core, ASP.NET Core, provider SDKs or host configuration. |
| `src/TayOs.Data` | PostgreSQL, EF migrations, owner-scoped stores, durable queue and persistence protection. May reference Core, not the dashboard or AppHost. |
| `src/TayOs.Panes` | Shared Blazor pane composition and fakeable pane inputs. References Core only; the web host registers concrete panes and supplies production inputs. |
| `src/TayOs.Panes.Overview` | The Overview pane (component, descriptor and scoped styles) as a Razor Class Library. A build check allows only Core and `TayOs.Panes` project references and no packages. |
| `src/TayOs.Panes.Workstreams` | The Workstreams pane (component and descriptor) as a Razor Class Library. It renders job progress and raises cancel and retry through the shared pane context; job execution and persistence stay in the host and `TayOs.Data`. The same build check as Overview applies. |
| `src/TayOs.Panes.Accounts` | The Accounts pane (component, descriptor and scoped styles) as a Razor Class Library. It uses `IAccountsPaneSource` for owner-scoped records and form destinations. The web host owns OAuth, provider configuration, and the antiforgery-protected POST endpoints. The pane build allows only Core, `TayOs.Panes`, and the ASP.NET Core shared framework. |
| `src/TayOs.Panes.Mail` | The Mail pane (component, descriptor and scoped styles) as a Razor Class Library. It reads and marks the saved Inbox through `IMailPaneInbox`, loads and changes the explicit mailbox selection through `IMailboxSelection`, and queues owner-scoped jobs through Core's `IAgentOrchestratorService`. Inbox queries, mailbox tools, provider sync and job execution stay in the host and `TayOs.Data`. The same build check as Accounts applies. |
| `src/TayOs.Panes.News` | The News pane (component, descriptor and scoped styles) as a Razor Class Library. It lists, adds, imports, edits and removes owner-scoped subscriptions and reads the saved digest through `INewsSubscriptionStore`, and queues the owner's feed refresh through Core's `IAgentOrchestratorService`. Feed validation and fetching (`PublicHttpFetcher` and its SSRF policy), article reading, the refresh job and scheduler, and persistence stay in the host and `TayOs.Data`. The same build check as Accounts applies. |
| `src/TayOs.Panes.Today` | The Today pane (component, descriptor, scoped styles and its `today.js` time-zone module) as a Razor Class Library. It reads and changes owner-scoped calendar inclusion through `ICalendarPaneSource`, reads and marks Needs you mail through `ITodayPaneInbox`, builds the agenda, conflicts and free time with Core's `CalendarAgenda`, and queues calendar and Inbox refreshes through Core's `IAgentOrchestratorService`. Outlook and Inbox sync, persistence and job execution stay in the host and `TayOs.Data`. The same build check as Accounts applies. |
| `src/TayOs.AppHost` | Aspire AppHost. Composes the web app, PostgreSQL and the Redis cache for local development. |
| `tests/os-web.Tests` | Dashboard, job handler and sign-in tests. See [its README](tests/os-web.Tests/README.md). Extension tests stay next to the extension. |
| `tests/TayOs.Core.Tests` | Plain unit tests for `src/TayOs.Core` (contract rules, persisted enum and JSON shapes, dependency boundary). It references only Core, so it needs no Aspire, database or web host. |
| `tests/TayOs.Data.Tests` | Database-free persistence unit tests. No Aspire, web host or container runtime. |
| `tests/TayOs.Panes.Tests` | Database-free composition and rendering tests using synthetic pane descriptors and inputs. |
| `tests/TayOs.Panes.Overview.Tests` | bUnit tests that render the Overview pane from synthetic work items. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Workstreams.Tests` | bUnit tests that render the Workstreams pane from synthetic job states and fake cancel and retry callbacks. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Accounts.Tests` | bUnit tests for connected and disconnected states, account actions, and antiforgery form fields using fake pane inputs. No Aspire, database or credentials. |
| `tests/TayOs.Panes.Mail.Tests` | bUnit tests for Inbox groups and filters, mark handled, mailbox selection and job queueing using fake pane inputs. No Aspire, database, credentials or mailbox account. |
| `tests/TayOs.Panes.News.Tests` | bUnit tests for subscriptions and the digest, feed refresh, adding feeds, OPML preview and import, edit conflicts and removal using fake pane inputs. No Aspire, database, network requests or credentials. |
| `tests/TayOs.Panes.Today.Tests` | bUnit tests for the agenda, conflicts and free time, calendar inclusion, Needs you and mark handled, refresh queueing and active jobs using fake pane inputs. No Aspire, database, Outlook or mailbox account, or network requests. |
| `tests/TayOs.Data.IntegrationTests` | PostgreSQL tests for migrations, owner isolation, persistence and queue leases. |
| `tests/TayOs.Testing.AppHost` | Test-only support library. Both integration suites use its Aspire fixture, which starts only the production AppHost's PostgreSQL resource and creates a database per test. |
| `Dockerfile` | Production image for `src/os-web`. |
| `deploy/` | Self-hosting stack: Docker Compose, Caddy, Authelia and `init-secrets.sh`. |
| `.github/extensions/taylor-os` | Copilot CLI extension (canvas, mailbox tools, workflows). Separate from the dashboard. |
| `.github/workflows` | CI for .NET, the extension and the container image. |

## Dashboard panes

The host registers panes in display order in `PaneViewExtensions`. `TayOs.Panes` supplies `AddPaneView<TPane>()`,
the shared render context and pane input interfaces. The host adapts its stores and account settings to those
interfaces and panes use Core's `IAgentOrchestratorService` to queue jobs. Keep owner IDs explicit in every operation.

The shared library has no Razor assets. Pane libraries such as `TayOs.Panes.Overview`, `TayOs.Panes.Accounts`, `TayOs.Panes.Mail`, `TayOs.Panes.News` and `TayOs.Panes.Today` ship their scoped CSS as static
web assets, which the host's `TayOs.styles.css` bundle imports from `_content/`. The host still serves
`TayOs.styles.css` (including the shell and remaining pane styles), and `theme.js` and `themes.css` at their existing URLs. The Today pane's `today.js` module is an RCL static web asset served at `_content/TayOs.Panes.Today/today.js`. The EF
model check still uses `TayOs.Data` for both its project and startup project.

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
known so unchanged messages aren't regenerated on every sync. A partial or invalid setup
logs the missing setting names or invalid setting, never the key. Sync jobs enqueue
owner-scoped embedding jobs only when configured. Provider timeouts, transport failures,
and temporary HTTP errors use the durable job retry policy; cancelling a job does not retry it.
The PostgreSQL image must include pgvector;
the migration creates its extension and an HNSW index for 1536-dimensional embeddings.
Other dimensions are supported with exact nearest-neighbor search.

## Build and test

```bash
dotnet build taylor-os.slnx --nologo
dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj
dotnet test taylor-os.slnx
npm test
npm run typecheck
```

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
