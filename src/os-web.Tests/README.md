# Web integration tests

These tests require a disposable local PostgreSQL instance. Set `TAYOS_TEST_POSTGRES` to a
loopback connection string with permission to create databases, then run:

```powershell
dotnet test src/os-web.Tests/os-web.Tests.csproj
```

Each test creates a uniquely named `tayos_test_*` database and drops only that database when
finished. The suite rejects non-loopback hosts and uses synthetic rows to exercise fresh
migrations, the legacy `EnsureCreated` upgrade, owner isolation, concurrency, and persisted
Data Protection keys. Durable job tests use synthetic handlers to exercise scoped execution,
competing claims, lane ordering, lease recovery, retry, cancellation, and partial outcomes.
Never point it at production or a shared database.

`ConnectedAccountTests` inject a deterministic `FakeEmailProvider` through the same provider
interface and keyed DI registrations used by Graph and Gmail. It seeds synthetic mailboxes
and messages per owner and account, simulates connection failures, and records write attempts.
The tests exercise the OAuth round trip against a loopback web host and disposable PostgreSQL;
they never contact providers or need registered clients, secrets, or real mailboxes. The fake
lives only in the test assembly and is not registered by the web app or AppHost.

The `.NET build and test` GitHub Actions job provides its own disposable PostgreSQL service.

## Authelia sign-in

Run on Linux (or inside WSL with Docker available there) with the .NET SDK selected by
`global.json`:

```bash
dotnet test src/os-web.Tests/os-web.Tests.csproj --filter FullyQualifiedName~AutheliaSignInTests
```

Aspire starts its own disposable PostgreSQL and pinned Authelia container for this test.
No `TAYOS_TEST_POSTGRES`, Graph credentials, public DNS, or machine-wide certificate trust
changes are needed. The test creates a short-lived CA, signing keys, OAuth client secret
and two synthetic users in a temporary directory. The web processes and test clients trust
only that fixture CA for the test. The normal CI test command runs this test too.

The test exercises the actual Authelia authorization-code flow, stable issuer/subject mapping,
same-email owner isolation, rejection of wrong-issuer and wrong-audience tokens, and guessed
Blazor circuit IDs. To run only the database and service tests without Docker, use the
`FullyQualifiedName!~AutheliaSignInTests` filter.
