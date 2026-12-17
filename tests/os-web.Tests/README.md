# Web tests

Keep dashboard, provider, scheduler and job-handler tests in `os-web.Tests`. Put database-free
persistence tests in `TayOs.Data.Tests` and PostgreSQL cases that exercise only persistence in
`TayOs.Data.IntegrationTests`. Mark tests that need PostgreSQL or Aspire as `Category=Integration`;
new database-free web unit tests belong under `Unit/`.

The test project references the AppHost, so install the matching
[Aspire CLI](../../DEVELOPER.md#prerequisites) before building it or running tests.

Run the database-free tests without credentials or a local database:

```powershell
dotnet test tests/os-web.Tests/os-web.Tests.csproj --filter 'Category!=Integration'
```

For the full suite, start any container runtime Aspire supports (for example Docker, Podman, or
WSL containers) and trust the ASP.NET Core developer certificate with
`dotnet dev-certs https --trust`, then run:

```powershell
dotnet test taylor-os.slnx
```

The tests don't select or probe a runtime themselves. Each integration test starts the AppHost with
Aspire.Hosting.Testing, and Aspire picks the runtime. Integration tests always run; if Aspire can't
start their containers, they fail. To select only the shared PostgreSQL integration tests, use
`--filter 'Database=Postgres'`.

The shared xUnit collection in `TayOs.Testing.AppHost` starts only the `postgres` resource
from `TayOs.AppHost` once per test assembly with Aspire.Hosting.Testing. No connection string, external database, or accounts are
required. Each test creates a uniquely named `tayos_test_*` database and drops only that
database when finished. Add `[PostgresFact]` or `[PostgresTheory]` and inject `PostgresFixture`
in the `AppHostCollection` collection. Use `CreateAppMigratedAsync()` when a test needs the
current app schema and `CreateEmptyAsync()` when it controls migrations or seeds a legacy
schema. The fixture accepts only a loopback endpoint and uses synthetic rows to exercise fresh
migrations, the legacy `EnsureCreated` upgrade, owner isolation, concurrency, and persisted
Data Protection keys. Durable job tests use synthetic handlers to exercise scoped execution,
competing claims, lane ordering, lease recovery, retry, cancellation, and partial outcomes.
Never point it at production or a shared database.

Local runs and the `.NET build and test` GitHub Actions job use the AppHost's pgvector-enabled
PostgreSQL image. The embedding migration installs the vector extension and creates an HNSW
index. CI reports PostgreSQL counts across all test projects and fails if any of these tests
are skipped or fewer than 56 execute.

The same job compares the EF model with its migration snapshot. To run the guard locally
without a database or credentials:

```powershell
dotnet tool restore
$env:TAYOS_DESIGN_CONNECTION_STRING = 'Host=127.0.0.1;Database=taylordb'
dotnet ef migrations has-pending-model-changes --project src/TayOs.Data --startup-project src/TayOs.Data
```

## Provider isolation

Tests must not contact real providers or use real accounts.

- **Copilot:** app code creates agents only through the owner-scoped `IAgentFactory`, which
  returns a Microsoft Agent Framework `AIAgent` ([#79](https://github.com/twsouthwick/taylor-os/issues/79)).
  Tests use `Fakes/FakeAIAgent`, which returns scripted replies, `AgentResponse`s (for example a
  tool call) or exceptions, records its input, and honors cancellation. `FakeMailContentSource`
  reads owner-keyed synthetic mail from a `FakeEmailProvider` (the connected-account fake), can
  simulate its connection failures, and records reads. `FakeAgentFactory` can stall agent
  start-up. `CopilotJobHandlerTests` cover typed output, malformed output, tool-call attempts,
  cancellation, start-up and run timeouts, sender minimization, failure mapping and cross-owner
  access without starting the Copilot runtime.
- **Embeddings:** app code depends on `IEmbeddingGenerator<string, Embedding<float>>`. Tests use
  `Fakes/DeterministicEmbeddingGenerator`, which derives unit vectors from a SHA-256 hash.
- `AddTayOsAiProviders()` registers the fail-closed Copilot agent factory; embeddings have
  no registration until all three endpoint/model/key settings are provided. `AddTayOsCopilotJobs()` registers the Copilot-backed
  `CopilotAgentFactory`, whose default GitHub authorization provider is unconfigured, so it throws
  `GitHubAuthorizationRequiredException` before any runtime starts. Register fakes before calling
  either; earlier registrations take precedence.
- **Graph and Google:** `ConnectedAccountTestHost` injects `FakeEmailProvider` through the same keyed
  DI interface as the hosted providers. The fake seeds synthetic mailboxes and messages per owner
  and account, simulates connection failures, and records write attempts. `SyncInboxJobHandlerTests`
  call the handler directly with its deterministic Inbox change log (paging, cursor expiry and
  mid-sync failures), NSubstitute doubles of `IInboxStore` and `IConnectedAccountStore`,
  `Fakes/FakeTokenEndpoint` and a `FakeTimeProvider`. `EmbedMessagesJobHandlerTests` drive the real
  `EndpointEmbeddingGenerator` against `Fakes/FakeEmbeddingEndpoint`. The Inbox and embedding
  stores' owner isolation, paging, write fences and rollback run against PostgreSQL in
  `TayOs.Data.IntegrationTests`; dashboard tests seed saved Inbox state with
  `Infrastructure/InboxDatabaseTest`. Neither the OAuth unit tests nor the hosted flow access live
  mailboxes or require provider credentials. The fake is not registered by the web app or AppHost.
- Job tests use local synthetic `IJobHandler<TPayload>` implementations.
- **Cache:** `SharedCacheTests` use `Fakes/InMemoryDistributedCache` as the Redis layer (HybridCache
  ignores `MemoryDistributedCache`), so no Redis is needed. `SharedCacheRedisTests` checks the
  AppHost's Redis wiring against the real container that Aspire starts.

## Time and test doubles

For consumer tests, substitute the persistence interface (for example `INewsSubscriptionStore`
or `IJobQueue`) without registering an EF context. Keep tests of owner scopes, grant and lease
fences, and database transactions on the real implementations with the PostgreSQL fixture.

Production code reads the current time from an injected `TimeProvider` rather than
`DateTimeOffset.UtcNow` or `DateTime.UtcNow`. (`PublicHttpFetcher` is the exception: it computes
`Retry-After` backoff for a `MemoryCache` whose expiry uses the system clock.) The web app registers
`TimeProvider.System`. In tests, pass a `FakeTimeProvider` (from
`Microsoft.Extensions.TimeProvider.Testing`) and call `Advance` or `SetUtcNow` to cross expiry and retry
boundaries exactly, for example the five-minute prepared-operation window or session lifetimes.
Pass `TimeProvider.System` only when the test doesn't depend on time. Don't write hand-rolled `TimeProvider` subclasses.

Use NSubstitute for narrow interaction doubles: an interface with one or two members where the test
only needs to return a canned value, throw, or verify a call (for example
`Substitute.For<IGitHubAuthorizationProvider>()` in `CopilotJobHandlerTests`). Keep or extend a
hand-written fake under `Fakes/` when the double has behavior that several tests share, such as
`FakeEmailProvider`'s owner-keyed mailboxes and scripted Inbox change log, `FakeAIAgent`'s scripted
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
The AppHost uses the same `AddAutheliaSignIn` registration as local development, including its
HTTPS setup: Authelia serves Aspire's developer certificate and the web clients trust it through
`WithDeveloperCertificateTrust`. The test replaces the default user with two synthetic users, and
`--TaylorOsTestOidc:Enabled=true` adds a second web client to check wrong-issuer rejection.
No external database, Graph credentials, public DNS, or custom certificates are needed. The test
configures its own password and OAuth client secret, and its HTTP clients rely on the same trusted
developer certificate. The normal CI test command runs this test too.

The test exercises the actual Authelia authorization-code flow, stable issuer/subject mapping,
same-email owner isolation, rejection of wrong-issuer and wrong-audience tokens, and guessed
Blazor circuit IDs. The Authelia and Redis tests use their own AppHost lifetimes, serialized
with the shared PostgreSQL fixture so their starts don't race to build the web project.
