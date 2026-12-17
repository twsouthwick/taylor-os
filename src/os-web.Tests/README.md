# Web persistence integration tests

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

The `.NET build and test` GitHub Actions job provides its own disposable PostgreSQL service.
