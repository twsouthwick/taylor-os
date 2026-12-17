# Web database migrations

The web app applies EF Core migrations at startup under a PostgreSQL advisory lock that also
covers baseline inspection and reset, serializing concurrent startups. Runtime database
configuration comes from Aspire's `taylordb` reference; migration tooling uses
`TAYOS_DESIGN_CONNECTION_STRING` only to construct the design-time provider.

The migration bootstrap recognizes the exact legacy `EnsureCreated` table shape. If it finds that
schema without migration history, it discards the old global mailbox selections and prepared
approvals before applying the owner-scoped schema. Partial or mixed baselines are rejected before
any tables are dropped. Legacy records have no trustworthy owner and must not be adopted.
Existing MSAL cache entries are also not reused: new token-cache names include the owner ID.
Deleting a mailbox account revokes its prepared approvals, without affecting other owners.

## Data Protection keys

Outside Development, startup requires `DataProtection:CertificatePath` (environment variable
`DataProtection__CertificatePath`) pointing to an independently managed PKCS#12/PFX certificate
with an RSA private key. Set `DataProtection__CertificatePassword` from protected configuration if
the file requires a password. Keep the PFX outside PostgreSQL and out of source control, and give
each web replica access to the same certificate. Retain the certificate for as long as its
protected payloads must be readable. With a certificate, the PostgreSQL key ring stores only
wrapped key material. Development without a configured certificate uses in-memory keys that
are lost on restart; it never writes unencrypted keys to PostgreSQL.

The persistence integration tests use only synthetic data and a disposable loopback PostgreSQL
instance; see `src/os-web.Tests/README.md`.
