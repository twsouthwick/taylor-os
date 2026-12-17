# Web database migrations

The web app applies EF Core migrations at startup. Runtime database configuration comes from
Aspire's `taylordb` reference; migration tooling uses `TAYOS_DESIGN_CONNECTION_STRING` only to
construct the design-time provider.

The migration bootstrap recognizes the exact legacy `EnsureCreated` table shape. If it finds that
schema without migration history, it discards the old global mailbox selections and prepared
approvals before applying the owner-scoped schema. Those records have no trustworthy owner and
must not be adopted. Existing MSAL cache entries are also not reused: new token-cache names
include the owner ID.

The persistence integration tests use only synthetic data and a disposable loopback PostgreSQL
instance; see `src/os-web.Tests/README.md`.
