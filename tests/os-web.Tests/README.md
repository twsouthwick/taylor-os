# Dashboard and library tests

The suite is unit-first: most behavior is covered by fast tests that need no container runtime,
database, Aspire, network or credentials, and a small, explicitly marked set runs against
PostgreSQL or the Aspire AppHost.

New to the repository? Start with the [developer quick start](../../DEVELOPER.md#developer-quick-start).

## Test projects

| Project | Contents | Needs |
|---|---|---|
| `os-web.Tests` | Host DI and tab order, dashboard shell and sign-in, startup migrations, host-owned providers, adapters, durable job wiring, and the Tasks module's scheduled refresh, write-and-refresh lock race and queued-write admission on PostgreSQL. Pane-to-host tests here exercise production inputs or jobs, not isolated component behavior. | Unit tests: nothing. Integration tests: Aspire and a container runtime. |
| `TayOs.AI.Tests` | Copilot SDK adapter, agent and tool policies, embedding registration and generation, and Copilot session journaling and export. | Unit tests: nothing. Database cases: Aspire and a container runtime. |
| `TayOs.Data.Tests` | Database-free tests for `TayOs.Data`: store input checks, fences, protected payloads and model plugin boundaries. Offline PostgreSQL implementation tests run in `os-web.Tests`. | Nothing. |
| `TayOs.Data.IntegrationTests` | PostgreSQL persistence tests: migrations, owner isolation, concurrency, queues and persisted keys. Uses `[PostgresFact]` and `[PostgresTheory]` for database cases; the fixture model test inspects Aspire resource wiring without starting a database. | Aspire and a container runtime. |
| `TayOs.Agents.Tests` | The Agents module: run admission, replay and lease recovery, deadlines, read tools, cards, the built-in catalog, private agents, cron schedules and run history. It references `TayOs.Agents` and tests it only through `AddAgents()`, `user.Agents` and the Core contracts Agents registers: `AgentUnitHost` composes it over in-memory stores and a scripted chat client, and the PostgreSQL cases compose `AddAgents()` with the job worker over a migrated database. | Unit tests: nothing. Database cases: Aspire and a container runtime. |
| `TayOs.Calendar.Tests` | The Calendar module through `AddCalendar()` and `TayOsTestHost`, with `InMemoryCalendarStore` replacing `ICalendarStore`: refreshes and the cached agenda, calendar selection and agent grants, and change previews and applies with their approval rules. | Nothing. |
| `TayOs.Home.Tests` | The Home module through `AddHome()` and `TayOsTestHost`, with `InMemoryHomeEntityStore` per owner and a scripted Home Assistant server: the allowlist, its per-account limit and owner isolation, the private-device confirmation, and refreshes with their privacy mapping, unavailable and reconnect states, and hourly area lookups that keep the last areas when one fails. | Nothing. |
| `TayOs.Media.Tests` | The Media module through `AddMedia()` and `TayOsTestHost`, with scripted `IMediaLibraryReader` accounts: continue watching and recently added reads, text and link cleaning, unavailable and reconnect states, and the read deadline with `FakeTimeProvider`. | Nothing. |
| `TayOs.Tasks.Tests` | The Tasks module through `AddTasks()` and `TayOsTestHost`, with `InMemoryTaskMutationStore` replacing `ITaskMutationStore`: refreshes and their stale, unavailable and reconnect states, snapshot reads, and fenced writes and queued write jobs with their checkpoint and receipt rules. | Nothing. |
| `TayOs.Provider.Google.Tests` | Google configuration and Gmail, Calendar and Tasks provider adapters tested with fake HTTP responses. | Nothing. |
| `TayOs.Provider.Microsoft.Tests` | Microsoft configuration and Outlook mail, calendar and To Do provider adapters tested with fake HTTP responses. | Nothing. |
| `TayOs.News.Tests` | The News module: fetching and the SSRF policy, robots handling, refresh and its schedule, OPML, subscriptions, publishers, the digest agent, the news stores and the News pane over the module's real inputs. It references `TayOs.News` and tests it only through `AddNews()`, `user.News` and the Core contracts News registers: `NewsSourceTestHost` composes it over in-memory stores and scripted HTTP, and `NewsPostgresHost` over a migrated PostgreSQL database with the job worker. `RssFeedStateTests` cover the RSS provider's migrations, credential fencing, atomic state writes and cleanup. | Unit tests: nothing. Database cases: Aspire and a container runtime. |
| `TayOs.Provider.Rss.Tests` | RSS, Atom and OPML parsing. | Nothing. |
| `TayOs.Testing.AppHost` | Shared support, not a test project: `TestAppHost`, the `AppHostCollection` fixture, `PostgresFixture`, `PostgresTestDatabase`, `FaultInterceptor` and the `[PostgresFact]`/`[PostgresTheory]` attributes. | Referenced by the projects that run integration tests. |
| [`TayOs.Testing.Fakes`](../TayOs.Testing.Fakes/README.md) | Shared unit-test support: `TayOsTestHost`, in-memory job and account state, owner changes, and scripted HTTP and chat clients. | Nothing. |
| `TayOs.Core.Tests` | Job state and serialized contracts, calendar agenda and the Core dependency boundary. | Nothing. |
| `TayOs.Panes.Tests` | Shared pane composition, identity and namespace boundaries, plus bUnit tests with fake inputs in `tests/TayOs.Panes.Tests/<Pane>/`, matching the pane folders in `src/TayOs.Panes/`. | Nothing. |
| `TayOs.Today.Tests` | Today Paper curation and scheduling. | Unit tests: nothing. Database cases: Aspire and a container runtime. |
| `TayOs.Weather.Tests` | Weather providers, feature links, readings, place behavior and HTTP policy using fake HTTP responses and `FakeTimeProvider`. | Nothing. |

## Conventions

- Write one test class per production class, named `<Class>Tests` (for example `CopilotAgentTests`
  for `CopilotAgent`). Put it in the test project that matches the production assembly, under
  `Unit/` for database-free tests, or in the matching pane folder for pane component tests.
  Older scenario classes such as `NewsFeedTests` span several types; add new cases to the class
  for the type under test instead.
- Test behavior, not shape: don't add tests for plain records, DTOs or entities, constants, or
  framework behavior.
- Use NSubstitute for narrow doubles and `FakeTimeProvider` for time (see
  [Time and test doubles](#time-and-test-doubles)).

## Test structure

- Name new and touched tests with sentences that describe behavior, such as
  `AChangeRebuildsOnlyTheChangedResortAndKeepsTheSavedOrder`. Don't rename old tests in bulk.
- Put `// Arrange`, `// Act` and `// Assert` on their own lines above their sections. Use one Act.
  If there's no setup, leave `// Arrange` empty. Use `// Act & Assert` only for a one-line throw check.
- Test modules and providers only through their public APIs. Use `TayOsTestHost` to compose the
  system under test through its public registration, registering fake public store contracts before
  `Add<Area>()` and asserting through the user's features. Don't use reflection into internals,
  `InternalsVisibleTo`, or compiled-in module source.
- Assert outcomes: results, saved fake state, rendered output or published changes. Use
  `Received()` only when the interaction itself is the contract, such as never writing to a provider.
- Prefer database-free unit tests. Use PostgreSQL only when the assertion depends on query
  translation or filtering, locks or `SKIP LOCKED`, transactions or isolation, constraints or unique
  indexes, migrations, collation, `jsonb`, or vector SQL.

`TestConventionTests` requires the section comments outside the checked-in
[`TestStructureAllowlist.txt`](../TestStructureAllowlist.txt) and caps PostgreSQL test methods
at 194 (a theory counts once). Don't add allowlist entries or raise the ceiling; remove legacy
paths as they become compliant and lower the ceiling as PostgreSQL coverage moves to unit tests.

## Categories and filters

Mark every test class (or, in a mixed class, every test) with exactly one category. The unit filter
excludes only `Category=Integration`, so a test without a category still runs as a unit test and
must not need PostgreSQL or Aspire:

- `[Trait("Category", "Unit")]` needs no container runtime, database, Aspire, network or
  credentials.
- `[PostgresFact]` and `[PostgresTheory]` (from `TayOs.Testing.AppHost`) add `Category=Integration`
  and `Database=Postgres`. Use them for every test that creates a database through `PostgresFixture`.
- `[Trait("Category", "Integration")]` marks other tests that build or start the AppHost with
  Aspire.Hosting.Testing: `AutheliaSignInTests`, `AutheliaDevelopmentTests`,
  `SharedCacheRedisTests` and `PostgresFixtureTests`.
- `TodayPaperPrintTests` also carries `Category=Integration` (and `Browser=Chromium`). It prints The Today Paper
  through headless Chromium with Playwright and reads the PDF with PdfPig. It uses `TAYOS_CHROMIUM`, an installed
  Chrome or Chromium, or a Playwright browser download; without one it skips locally and fails in CI. Its fixtures
  block external browser requests and exercise Material, Fluent and Cupertino at phone and desktop widths.
  PDFs and screenshots go to `TAYOS_PRINT_ARTIFACTS`, or `today-paper-print` under the test output.
- The Weather layout tests (`WeatherOverviewLayoutTests`, `WeatherConditionsLayoutTests`,
  `WeatherHourlyGraphLayoutTests`, `WeatherDailyOutlookLayoutTests` and `WeatherTodayCardLayoutTests`)
  carry the same traits and find Chromium the same way. They lay out bUnit-rendered markup at
  375, 768, 1280 and 1920 CSS px with the app's style sheets, served by `PaneLayoutPage`, and
  check layout and overflow. Build `TayOs.Panes` first so its scoped styles exist.
- `DesignStyleBrowserTests` carries the same traits and finds Chromium the same way. It starts the real `App` with
  fixture owners and an in-memory design store, and checks that each owner's saved design style is in the first
  response, survives reloads and navigation, and never comes from browser storage. It also exercises the real
  Blazor reconnect flow with a dropped WebSocket and simulated restart responses, and checks the recovery dialog
  in Material, Fluent, and Cupertino at phone and desktop widths.

For live Blazor browser tests, register `ServeSubresourcesAsync` on the browser context before the
first navigation so Chromium network changes cannot interrupt delivery of the bootstrap scripts.
Use `WaitForDashboardNavigationReadyAsync` after loading an interactive page; the route does not
replace the shared readiness wait.

Unit tests in a class that also has PostgreSQL tests carry the `Unit` trait on the method.
Prefer a separate unit class when the tests don't need the fixture, as in
[`NewsSubscriptionUnitTests`](../TayOs.News.Tests/Unit/NewsSubscriptionUnitTests.cs) in `TayOs.News.Tests`.

`os-web.Tests` and `TayOs.Data.IntegrationTests` reference the AppHost, so install the matching
[Aspire CLI](../../docs/developer/development.md#prerequisites) before building the solution or running tests.

Run the unit tests without a container runtime, credentials or a local database:

```powershell
dotnet test taylor-os.slnx --filter 'Category!=Integration'
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'FullyQualifiedName~PaneViewRegistrationTests'
dotnet test tests/TayOs.Core.Tests/TayOs.Core.Tests.csproj
dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj
dotnet test tests/TayOs.Panes.Tests/TayOs.Panes.Tests.csproj
```

Run the same unit suite with the built-in collector using
`dotnet test taylor-os.slnx --filter 'Category!=Integration' --collect 'Code Coverage'`.
For file fixtures copied to the test output, set their `TargetPath` to the relative item path so
MSBuild preserves the `Fixtures/` directory through symlinks. Resolve fixtures from
`AppContext.BaseDirectory`, not from the working directory or the source checkout.

On Linux, if MSBuild receives a solution path through a symlink (for example, `/home` when it
points to `/var/home`), it stops before Razor runs and reports the canonical directory.
From the repository root, run `cd -P .` and use the relative solution path above.

To run just one pane's tests, add a namespace filter such as
`--filter 'FullyQualifiedName~TayOs.Panes.Tests.Calendar'`. To run just the boundary checks,
use `--filter 'FullyQualifiedName~PaneNamespaceBoundaryTests'` in the same project.
For the [assembly layering](../../docs/developer/architecture.md#assembly-layering) checks, run
`dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'FullyQualifiedName~ProviderBoundaryTests'`.

## Coverage report

From the repository root, run `python3 scripts/test-coverage.py` to collect unit line coverage.
Add `--postgres` to also collect PostgreSQL coverage via the shared AppHost fixture and see
the per-assembly count of lines hit by PostgreSQL tests but not by unit tests. The report merges
hits by source path and line, so testing the same source in multiple projects doesn't double-count
it. A separate, non-required .NET CI job publishes the summary with no coverage minimum or failing
gate; the required tests run without instrumentation.

## Aspire end-to-end set

A few integration tests exercise the real runtime topology end to end through the AppHost. Keep
full-host coverage limited to startup and wiring; tests that need real SQL but not the full web
runtime use the shared PostgreSQL fixture:

- **OIDC sign-in and app startup with migrations:** [`AutheliaSignInTests`](AutheliaSignInTests.cs)
  starts the web app, a disposable PostgreSQL database that the app migrates on startup, and
  Authelia, then signs in through the real authorization-code flow.
- **Connected-account OAuth:** [`ConnectedAccountFlowTests`](ConnectedAccountFlowTests.cs) runs one
  connect, reconnect and removal flow over loopback HTTP against Aspire PostgreSQL.
- **Two-user rollout smoke path:** [`TwoUserSmokeTests`](TwoUserSmokeTests.cs) gives two owners
  synthetic Gmail connections with colliding message ids, then runs Copilot classification (a
  scripted `FakeAIAgent`), a cleanup preview and a confirmed apply through `JobWorker`, and checks the
  moves `FakeMailProvider` records instead of writing to a provider. It checks owner isolation, typed output and
  the preview/apply safeguards. See the [rollout gates](../../deploy/OPERATIONS.md#rollout-gates).
- **Shared cache:** [`SharedCacheRedisTests`](SharedCacheRedisTests.cs) checks the AppHost's Redis
  wiring against the real container. It awaits `SetAsync` before inspecting the Redis key;
  HybridCache can return a `GetOrCreateAsync` result before its distributed write finishes.

For job wake-up and owner subscription behavior, run `dotnet test tests/TayOs.Data.Tests/TayOs.Data.Tests.csproj --filter FullyQualifiedName~JobSignalsTests`.
Worker execution and retry behavior remain in `os-web.Tests` (`JobWorkerTests`).

### Focused Calendar and News tests

`TayOs.Calendar.Tests` covers refreshes, selection, previews and applies without PostgreSQL.
`CalendarSyncTests` covers provider selection, sync and Today rendering. The PostgreSQL
`CalendarModuleTests` use `AddCalendar()` and a synthetic provider to cover scheduling, the real
store's selection revisions, the approval fence, write receipts, unreadable payloads and retention
without accessing a live calendar.
News feed validation, OPML confirmation, pane behavior, refresh orchestration, subscription owner
isolation and stale edits, and per-owner article retention live in `TayOs.News.Tests`.
[`NewsRefreshTests`](../TayOs.News.Tests/NewsRefreshTests.cs) queues News refresh jobs and runs
them through `JobWorker` with a migrated PostgreSQL database. Followed-list refresh, scheduling,
and the store contracts' database behavior live in [`NewsOpmlSyncJobTests`](../TayOs.News.Tests/NewsOpmlSyncJobTests.cs),
[`NewsRefreshSchedulingTests`](../TayOs.News.Tests/NewsRefreshSchedulingTests.cs) and the PostgreSQL tests under
[`Data`](../TayOs.News.Tests/Data).

`os-web.Tests` covers how the host composes News: the News digest as an agent workflow
(`NewsDigestAgentTests`), Today Paper and startup without a feed provider. `ProviderStartupTests`
also starts the host with each combination of Mail, Calendar and News and runs Daily Briefing over
the sources that remain. Database cases share `PostgresFixture` from `TayOs.Testing.AppHost`.

```powershell
dotnet test tests/TayOs.Calendar.Tests/TayOs.Calendar.Tests.csproj
dotnet test tests/TayOs.News.Tests/TayOs.News.Tests.csproj --filter 'Category!=Integration'
dotnet test tests/TayOs.News.Tests/TayOs.News.Tests.csproj --filter 'Database=Postgres'
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'Database=Postgres&(FullyQualifiedName~CalendarModuleTests|FullyQualifiedName~CalendarSyncTests)'
dotnet test tests/TayOs.Data.IntegrationTests/TayOs.Data.IntegrationTests.csproj --filter 'Database=Postgres&FullyQualifiedName~CalendarSyncEligibilityTests'
```

## Running the full suite

For the full suite, start any container runtime Aspire supports (for example Docker, Podman, or
WSL containers) and trust the ASP.NET Core developer certificate with
`dotnet dev-certs https --trust`, then run:

```powershell
dotnet test taylor-os.slnx
```

Container-backed tests start the AppHost with Aspire.Hosting.Testing, and Aspire picks the runtime.
If Aspire can't start their containers, those tests fail. Browser and opt-in live Copilot tests
have their own prerequisites. To select only the shared PostgreSQL integration tests, use
`--filter 'Database=Postgres'`.

The shared xUnit collection in `TayOs.Testing.AppHost` starts only the `postgres` resource
from `TayOs.AppHost` once per test assembly with Aspire.Hosting.Testing. No connection string, external database, or accounts are
required. Each test creates a uniquely named `tayos_test_*` database and drops only that
database when finished. Add `[PostgresFact]` or `[PostgresTheory]` and inject `PostgresFixture`
in the `AppHostCollection` collection. Use `CreateAppMigratedAsync()` when a test needs the
current app schema and `CreateEmptyAsync()` when it controls migrations. The fixture accepts only
a loopback endpoint and uses synthetic rows to exercise the fresh migration, the startup
migration lock, owner isolation, concurrency, and persisted Data Protection keys. Durable job tests use synthetic handlers to exercise scoped execution,
competing claims, lane ordering, lease recovery, retry, cancellation, and partial outcomes.
Never point it at production or a shared database.

Local runs and the `.NET build and test` GitHub Actions job use the AppHost's pgvector-enabled
PostgreSQL image. The migration installs the vector extension and creates an HNSW index. CI reports PostgreSQL counts across all test projects and fails if any of these tests
are skipped or fewer than 56 execute.

The same job compares the platform and all plugin EF design-time models with their snapshots.
`ProviderBoundaryTests` covers every plugin migrations context registered by the host, plus
the composed platform model. To run the EF guards locally without a database or credentials:

```powershell
dotnet tool restore
dotnet ef migrations has-pending-model-changes --project src/TayOs.Data.Postgres --startup-project src/TayOs.Data.Postgres --context TayOsDbContext
dotnet ef migrations has-pending-model-changes --project src/TayOs.Data.Postgres --startup-project src/os-web --context RssMigrationsDbContext
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter FullyQualifiedName~ProviderBoundaryTests
```

## Provider isolation

Tests must not contact real providers or use real accounts.

### Personal mail scenarios

| Scenario | Evidence |
| --- | --- |
| Enable automatic triage for one mailbox; connection alone, another owner and a replaced grant do not authorize it | `InboxTriageDatabaseTests`, `MailTabTests` |
| Backfill the Inbox, then process changes; a crashed attempt resumes without redoing saved inference, and unchanged threads reuse their results | `InboxTriageDatabaseTests` |
| Retrieve entire Outlook and Gmail conversations, including earlier sent or archived messages, without loading attachments or resources | `InboxReaderTests` |
| Keep a request at the end of a long message through reduction; reject invented model references and stop before dispatch if consent changed | `InboxTriageTests` (`TayOs.Mail.Tests`), `InboxTriageDatabaseTests` |
| Report incomplete coverage and keep the last good result and action completion; display it on Today after a background update without a refresh click | `InboxTriageDatabaseTests`, `MailTabTests` |

- **News extraction:** refresh-job tests script article HTTP through `NewsSourceTestHost`.
  `NewsArticleReadTests` exercise the real reader through News's refresh job and assert the saved
  articles. Runtime article and feed reads still share the same public fetcher.
- **Delegated OAuth refresh:** substitute `IDelegatedTokenRefresher` in Inbox and Calendar
  consumer tests to drive grant failures independently of HTTP. Test the real refresher over a
  fake transport. Runtime callers pass their existing no-redirect clients and clock timestamps;
  token persistence and revision fencing stay with the jobs.

- **Copilot:** app code creates agents only through the owner-scoped `IAgentFactory`, which
  returns a Microsoft Agent Framework `AIAgent` ([#79](https://github.com/twsouthwick/taylor-os/issues/79)).
  Tests use `Fakes/FakeAIAgent`, which returns scripted replies, `AgentResponse`s (for example a
  tool call) or exceptions, records its input, and honors cancellation. `FakeMailContentSource`
  reads owner-keyed synthetic mail from a `FakeMailProvider` (the connected-account fake), can
  simulate its connection failures, and records reads. `FakeAgentFactory` can stall agent
  start-up. `CopilotJobHandlerTests` cover typed output, malformed output, tool-call attempts,
  cancellation, start-up and run timeouts, sender minimization, failure mapping and cross-owner
  access without starting the Copilot runtime. `CopilotToolPolicyTests`, `CopilotSessionErrorsTests`
  and `CopilotAgentTests` cover the empty tool allowlist, the mapping of SDK session errors to
  `CopilotFailure`, and fail-closed tool attempts through a scripted turn runner.
  `CopilotAgentFactoryTests` check the session options (no tools, deny-all hooks), that agents need a
  valid configured `COPILOT_GITHUB_TOKEN`, and that the factory selects in-process hosting with
  explicit authentication, without starting a runtime. `CopilotTokenSourceTests` cover the AppHost's token
  order (parameter, `COPILOT_GITHUB_TOKEN`, then `gh auth token` for local runs only) with a scripted
  gh; `TestAppHost` sets `Copilot:UseGitHubCliToken=false`, so AppHost tests never read a gh token.
  `CopilotLiveTests` call the real runtime with synthetic mail and are skipped unless
  `TAYOS_COPILOT_LIVE_TEST=1` and `COPILOT_GITHUB_TOKEN` are set; see the
  [Copilot runbook](../../src/os-web/Data/COPILOT-RUNBOOK.md). `MailAgentRunnerTests` cover summarizing a selected message and refusing another owner's
  message before anything is sent.
- **Embeddings:** app code depends on `IEmbeddingGenerator<string, Embedding<float>>`. Tests use
  `DeterministicEmbeddingGenerator` (`tests/TayOs.AI.Tests/Fakes/AgentFakes.cs`), which derives unit vectors from a SHA-256 hash.
- `builder.TayOs.AddAI()` registers the Copilot-backed `CopilotAgentFactory`, which throws
  `AiProviderNotConfiguredException` before any runtime starts when `COPILOT_GITHUB_TOKEN` isn't set, and
  the `IChatClient` over it; embeddings have no registration until all three endpoint/model/key settings
  are provided. Register fakes before calling it; earlier registrations take precedence. The SDK adapter,
  embedding and session journal tests live in `tests/TayOs.AI.Tests`; os-web.Tests links its
  `FakeAIAgent`, `FakeAgentFactory` and `DeterministicEmbeddingGenerator`.
- **Graph and Google:** `ConnectedAccountTestHost` registers `FakeAccountProvider`, keyed like the
  hosted `IAccountProvider`s, over `FakeMailProvider`. `UseFakeAccountLinks()` replaces the real
  Google and Microsoft account links with one that runs the keyed fake's link, so fakes bind accounts
  stored in the real provider tables. The host also points its OAuth backchannel at the fake's
  token and user info endpoints (`FakeMailProvider.OAuthEndpoints`). The fake seeds synthetic mailboxes and
  messages per owner and account, simulates connection failures, and records write attempts. Its
  accounts get Inbox reads and cleanup moves through the real `InboxChangesFeature` base and
  `MailMoveFeature`, so the account's token source runs as it does in production.
  `TayOs.Mail.Tests` composes `AddMail()` through `TayOsTestHost`, runs registered jobs as an
  opened owner, and replaces `IInboxStore`, `IMailFolderStore` and the cleanup contracts before
  module registration. It covers Inbox and watched-folder sync, Sent cursor recovery, briefing
  output validation, mailbox operation validation, cleanup preview planning (`CleanupPlanningTests`), and the
  cleanup preview, apply, unsubscribe and agentic cleanup turn handlers (`CleanupJobTests` and `CleanupAgentTests`)
  without PostgreSQL. Mail tab interactions use fake inputs in
  `TayOs.Panes.Tests/Mail`. Tests for SQL behavior compose `AddMail()` in `Infrastructure/InboxDatabaseTest`;
  `TayOs.Testing.Fakes/UserMailOverrides` is a decorator link that replaces a user's Mail content,
  classifications or threads, and `MailJobHost` uses it for the fakes a test registers.
  `InboxSyncScenarioTests` cover token persistence, grant and lease fences, and atomic saves;
  `InboxStoreScenarioTests` cover owner isolation, paging and rollback.
  `MessageEmbeddingScenarioTests` cover HNSW, vector storage, similarity SQL, and the
  lease and source-content fences at commit. `MessageBodySyncScenarioTests` cover body
  persistence, mailbox and owner isolation, retention, and stale-write fences.
  `CleanupScenarioTests`, `CleanupAgentScenarioTests`, `CleanupUnsubscribeScenarioTests` and
  `InboxBriefingScenarioTests` cover what only the real store can prove: eligibility and per-mailbox keep, learned and
  forgotten sender rules, keep-sender group actions and neighbour protection in an open preview, learned-vector neighbour
  protection, the apply-time recheck of each message, instruction scoping, confirmation and digest fencing,
  owner isolation, and the fences before each move and unsubscribe request. The PostgreSQL `MailModuleTests` cover approval ownership
  and scoped vector search. `EndpointEmbeddingGenerator` tests use `Fakes/FakeEmbeddingEndpoint`. Neither the OAuth unit tests nor the hosted flow access live
  mailboxes or require provider credentials. The fake is not registered by the web app or AppHost.
- **Message processing:** `TayOs.Mail.Tests` drives the public job registrations through
  `TayOsTestHost` with owner-scoped `IMessageDigestStore`, `IMessageEmbeddingStore`, and
  `IMessageBodyStore` fakes. Scripted chat and embedding clients exercise digest refresh and
  untrusted reply validation, vector refresh and failure decisions, and body backfill without
  a database. `MessageDigestScenarioTests` keeps the real grant-narrowing and digest-redaction
  check on PostgreSQL. `MessagesTabTests` covers rendering a synthetic chat thread's digest;
  `MessagesPaneSourceTests` covers owner isolation when looking up guessed thread keys.
- Job tests use local synthetic `IJobHandler<TPayload>` implementations.
- **Cache:** `SharedCacheTests` use `Fakes/InMemoryDistributedCache` as the Redis layer (HybridCache
  ignores `MemoryDistributedCache`), so no Redis is needed. `SharedCacheRedisTests` checks the
  AppHost's Redis wiring against the real container that Aspire starts.

## Time and test doubles

For consumer tests, substitute the persistence interface (for example `INewsSubscriptionStore`
or `IJobQueue`) without registering an EF context. Keep tests of owner scopes, grant and lease
fences, and database transactions on the real implementations with the PostgreSQL fixture.

For request, circuit and job tests, hand a synthetic user to the consumer, or open it with
`TayOsUsers.OpenAsync` for tests that exercise the feature chain. Don't resolve a user from DI or
pass an owner ID to user stores. [`CurrentUserTests`](Unit/CurrentUserTests.cs) covers request
and circuit identity, [`JobWorkerTests`](Unit/JobWorkerTests.cs) and
[`JobContextTests`](Unit/JobContextTests.cs) cover the job context, and
[`UserDbContextFactoryTests`](../TayOs.Data.IntegrationTests/UserDbContextFactoryTests.cs)
exercises the real user and system boundaries with two owners. For a pane reload, raise the
matching `ChangeTopic` through [`FakeOwnerChanges`](../TayOs.Panes.Tests/FakeOwnerChanges.cs)
and assert the pane rereads its inputs; don't force a shell refresh. For account features, test
the resolver's grants and settings in [`ConnectedAccountResolverTests`](Unit/ConnectedAccountResolverTests.cs).

Application code uses the BCL `TimeProvider` for current time, elapsed time, delays, timers and
deadlines. Inject it rather than reading `DateTime.UtcNow`, `DateTimeOffset.UtcNow` or
`Environment.TickCount*`, and use `Task.Delay(delay, timeProvider, ct)`, `PeriodicTimer(period,
timeProvider)` or a `CancellationTokenSource` created with the provider instead of wall-clock
`Task.Delay` or `CancelAfter`. The web app registers `TimeProvider.System`. The exceptions are:

- **Database-authoritative timestamps:** PostgreSQL `now()` stays the clock for lease, claim and
  queue decisions made inside SQL.
- **Framework-owned timeout configuration:** settings such as `HttpClient.Timeout`, OAuth and
  cookie lifetimes are passed to the framework, which applies them on its own clock.
- **AppHost and integration-test startup timeouts:** framework and test-harness timeouts that
  bound Aspire AppHost and container startup.

In tests, pass a `FakeTimeProvider` (from `Microsoft.Extensions.TimeProvider.Testing`) and call
`Advance` or `SetUtcNow` to cross expiry, retry and timer boundaries exactly, for example the
five-minute prepared-operation window, news crawler deadlines and cache expiry, the Copilot
mail run deadline, or the shared-cache fail-open bypass window.
Pass `TimeProvider.System` only when the test doesn't depend on time. Don't write hand-rolled
`TimeProvider` subclasses.

[`SharedCacheTests`](Unit/SharedCacheTests.cs) gates concurrent fetches with a completion signal,
checks the exact relative TTL sent to the distributed cache, and advances fake time for the fail-open
bypass. Run it with `dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter FullyQualifiedName~SharedCacheTests`.

In bUnit tests, give every JS interop setup a result (`SetResult`, `SetVoidResult` or
`SetException`), even when the test only checks its `Invocations`. bUnit fails a call that is
still pending after `BunitContext.DefaultWaitTimeout` (1 second) with
`JSRuntimeInvocationNotSetException`, so a slow run on a loaded machine crashes the component
partway through the test. Leave a setup pending only while the test is waiting on it, and set its
result before the test moves on.

Use NSubstitute for narrow interaction doubles: an interface with one or two members where the test
only needs to return a canned value, throw, or verify a call (for example
`Substitute.For<IMailClassificationStore>()` in `ClassifyMessagesJobHandlerTests`). Keep or extend a
hand-written fake under `Fakes/` when the double has behavior that several tests share, such as
`FakeMailProvider`'s owner-keyed mailboxes and scripted Inbox change log, `FakeAIAgent`'s scripted
replies and cancellation, or `InMemoryDistributedCache`. Don't replace those behavioral fakes with
substitutes configured inline.

## Authelia sign-in

The sign-in and connected-account security unit tests run without PostgreSQL or a network listener:

- [`OidcSignInTests`](Unit/OidcSignInTests.cs) covers issuer and subject validation, identity
  claims, and protocol failures.
- [`ConnectedAccountOAuthTests`](Unit/ConnectedAccountOAuthTests.cs) covers OAuth initiation,
  callback origin, correlation, state and session checks, grant handling, and account removal.
- [`OwnerCircuitFilterTests`](Unit/OwnerCircuitFilterTests.cs) covers circuit ownership, session
  changes, and malformed disconnect forms.
- [`OwnerSessionsTests`](Unit/OwnerSessionsTests.cs) covers session revocation and expiry, and
  circuit cleanup.
- [`DashboardOriginsTests`](Unit/DashboardOriginsTests.cs) covers trusted origins for Blazor
  requests and the configured HTTPS origin.

[`ConnectedAccountTestHost`](Infrastructure/ConnectedAccountTestHost.cs) wires up the real OAuth
routes with a keyed fake provider, an injected account store and clock, and a synthetic signed-in
browser that handles session and correlation cookies and antiforgery tokens. The OAuth unit tests
use its in-memory `TestServer` with a substitute store. The single hosted OAuth integration test,
[`ConnectedAccountFlowTests`](ConnectedAccountFlowTests.cs), instead uses loopback HTTP and a
disposable Aspire PostgreSQL database to verify connect, reconnect and removal without replacing
the owner's sign-in session. [`OwnerSignInTests`](OwnerSignInTests.cs) separately covers owner
mapping, migration, and cross-owner mailbox and job isolation using the same PostgreSQL fixture.

Run the existing Authelia integration test alongside the hosted OAuth flow as part of the full
suite, or select Authelia on its own on any OS with an Aspire-supported container runtime and a
trusted developer certificate:

```powershell
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter FullyQualifiedName~AutheliaSignInTests
```

Aspire starts its own disposable PostgreSQL and pinned Authelia container for this test.
The AppHost uses the same `AddAuthelia()` resource and `WithReference(authelia)` wiring as local
development: Authelia serves Aspire's developer certificate and the web clients trust it through
`WithDeveloperCertificateTrust`. The test replaces the default user with two synthetic users, and
`--TaylorOsTestOidc:Enabled=true` adds a second web client to check wrong-issuer rejection.
No external database, Graph credentials, public DNS, or custom certificates are needed. The test
configures its own password and OAuth client secret, and its HTTP clients rely on the same trusted
developer certificate. The normal CI test command runs this test too.

The test exercises the actual Authelia authorization-code flow, stable issuer/subject mapping,
same-email owner isolation, rejection of wrong-issuer and wrong-audience tokens, and guessed
Blazor circuit IDs. The Authelia and Redis tests use their own AppHost lifetimes, serialized
with the shared PostgreSQL fixture so their starts don't race to build the web project.
