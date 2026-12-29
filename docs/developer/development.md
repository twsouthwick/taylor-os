# Development

[Developer guide](../../DEVELOPER.md) · [Guide index](README.md)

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
[Shared cache](../../src/os-web/Data/README.md#shared-cache) for what may be cached.

Once `os-web` is healthy, open **Manage (pgweb)** on the `postgres` resource in the Aspire
dashboard to browse schemas, tables, and columns. PgWeb connects to `taylordb` automatically with
the local PostgreSQL administrator login. Its `--readonly` flag only limits queries sent through
PgWeb's own interface; it doesn't reduce the login's database privileges. Its loopback port is
assigned by Aspire, and the viewer runs only in local development: it isn't included in published
deployments, the disposable sign-in test, or the `Testing` environment used by Aspire tests.

[`Program.cs`](../../src/TayOs.AppHost/Program.cs) declares the dashboard and its dependencies.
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
Each owner opts in under **Settings → Connections**, in the group that uses the service. Existing
connections, feeds and places do not imply consent. GitHub Copilot and embeddings are separate choices
under **AI and assistance**.

### Try Tasks, Mail, and Calendar without connecting an account

In Development (including local Aspire), open **Settings → Connections → Development samples → Test provider** and turn on
**Sample Tasks**, **Sample Mail**, or **Sample Calendar** independently. In the corresponding
pane, refresh **Test provider (sample account)**. Tasks includes open and completed examples with
date-only and timed deadlines. Mail includes a populated Inbox with synthetic message details.
Calendar includes upcoming timed and all-day events; its selected calendar also appears in the live
Today agenda. These fixtures are read-only. Refreshes need no OAuth, credentials, additional resource,
or AI call, and samples are not copied into saved Today Paper editions.

Each sample starts off and is saved per user; choosing one is the provider's setup. Turning a sample
off hides its data without affecting the others. The provider and its data are unavailable outside
Development, even if the database was previously used in Development.

### Try Weather without a live forecast service

In Development, turn on **Sample Weather** in **Settings → Connections → Development samples → Test provider**.
Open **Weather** and choose **Sample Weather Place**. It shows synthetic current conditions and
hourly and daily forecasts in your preferred units, located in Seattle with times in Pacific time. No live provider configuration or calls are
needed. Radar and alerts are not covered. The read-only sample is not a saved place or a default.
Turning Sample Weather off hides it without changing your real places or preferences.

### Try News without an external feed

In Development, turn on **Sample News** in **Settings → Connections → Development samples → Test provider**.
**Sample News (Test provider)** appears alongside your other News sources. In **News**, select
**Refresh** to load three fictional stories and select any story to read its local excerpt.
Sample stories have no external links, are not sent to AI summaries, and require no URL, login,
or network setup.

Sample News starts off and is independent of the other sample settings. Turning it off or
disabling the Test provider hides the source and saved stories without affecting your other
feeds. Re-enabling restores the same source and stories. They're never shown outside Development.

### Registering integrations

Account registrations declare provider identity automatically. Other provider registrations call
`AddIntegrationProvider` with a stable ID and display name. A registered provider is set up by what the
owner configures for it (accounts, feeds, places, cameras), so it must not act for an owner who hasn't
configured anything. Set `RequiresSetup` only for providers with nothing of their own to configure, such
as AI services; those stay off until the owner chooses **Set up**. Check `user.Providers.RequireEnabledAsync`
with that metadata just before dispatch, including from jobs and previously bound features. Read the
handed user; never infer consent for a `RequiresSetup` provider from credentials or grants. Preserve the
usual configuration, grant, approval, and revision checks.

A provider that needs a shared, host-level API key registers with `AddKeyedIntegrationProvider` instead. It
reads the key once from `Providers:<id>:ApiKey` and registers a `ProviderHostKey` keyed by the provider ID. The
AppHost forwards each configured `<id>-api-key` parameter as that setting, as a secret. Without a key, Settings ›
Connections lists the provider as not configured and `RequireEnabledAsync` fails for every owner, so it makes no
requests. There are no per-owner keys.

- **TripCheck:** Set the AppHost secret `Parameters:tripcheck-api-key` to a subscription key from
  the [ODOT TripCheck Data portal](https://apiportal.odot.state.or.us/product#product=tripcheck-api-data).
  Owners then opt in under **Settings → Connections** before browsing or saving cameras with
  **Add connection → Choose traffic cameras**.
- **Connected accounts:** Development Authelia signs you into Taylor OS; it does not grant mailbox
  or calendar access. To try those integrations locally, configure the Microsoft or Google OAuth
  parameters in the [connected-account setup](../../src/os-web/Data/README.md#connected-outlook-and-gmail-accounts).
  Register the exact callback origin shown by the `os-web` endpoint and connect an account in
  **Settings → Connections**. A randomized port changes that callback, so use a stable local endpoint for
  repeated OAuth testing. Use fake providers for automated tests.
- **Copilot SDK:** `TayOs.AI`'s `CopilotAgentFactory` adapts the SDK for job handlers, which call it through `IChatClient`.
  The AppHost prefers the `Parameters:copilot-github-token` secret, then `COPILOT_GITHUB_TOKEN`,
  then, in local run mode only, the optional `gh auth token` fallback. Hosted containers use
  `COPILOT_GITHUB_TOKEN`. It's one server credential with Copilot access, not the dashboard
  user's OIDC identity or connected-account grant. Unconfigured Copilot jobs fail with an
  actionable message. See the [SDK and token policy](../../src/os-web/Data/README.md#copilot-job-handlers).
- **News:** Public RSS and Atom feeds don't require a provider token. For private feeds, see
  [News data sources](../../src/os-web/Data/README.md#news-subscriptions).
- **Weather:** Start the AppHost with `Weather__AllowNonCommercialOpenMeteo=true` for a non-commercial
  local run. The AppHost models Open-Meteo's geocoding and forecast APIs, NOAA/NWS radar and NWS
  alerts as separate external resources.
  Leave it off for everyday development and use fake HTTP responses and pane inputs in tests.
  See [hosted Weather](../../deploy/OPERATIONS.md#hosted-weather) for terms and quotas.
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
still go to the normal process output. See [Monitoring](../../deploy/OPERATIONS.md#monitoring) for self-hosting.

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
[the web test README](../../tests/os-web.Tests/README.md).

Modules and providers model their own tables with EF Core and `TayOs.Plugins` only. The host selects
PostgreSQL with `AddPostgres()`. The provider configures the migrations assembly for the platform and
plugin contexts. All production migrations, snapshots and provider factories live under
`src/TayOs.Data.Postgres/Persistence`. Migration IDs and history tables stay independent of the assembly name. See the
[database guide](../../src/os-web/Data/README.md) for schema, startup migration and protection rules.
