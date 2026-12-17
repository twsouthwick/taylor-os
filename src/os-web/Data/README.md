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

## Dashboard sign-in

Configure the web process with these environment variables; app settings files and user secrets
are not read for app sign-in:

| Variable | Value |
|---|---|
| `TAYOS_OIDC_AUTHORITY` | HTTPS base URL for the provider's OpenID Connect discovery |
| `TAYOS_OIDC_ISSUER` | Exact `issuer` from discovery for the allowed tenant, including any path or trailing slash |
| `TAYOS_OIDC_CLIENT_ID` | Confidential web application's client ID and expected ID-token audience |
| `TAYOS_OIDC_CLIENT_SECRET` | Client credential injected by the deployment's secret manager |

Serve Taylor OS over HTTPS and register `https://<dashboard-host>/signin-oidc` as the callback.
Use a tenant-specific issuer, not a wildcard or a multi-tenant discovery placeholder. The app
uses the authorization code flow with PKCE and a secure, HTTP-only session cookie and never
stores provider tokens. If any OIDC setting is absent or invalid, the app starts with sign-in
and data surfaces disabled. The database and Data Protection prerequisites still apply.

The `app_users` migration adds a unique `(issuer, subject)` identity mapped to a new owner on
first sign-in. It does not attach existing rows to new users. Email, when present in the ID token,
is display metadata only. Browser reconnects require the same signed-in owner and a circuit
known to that server; if the server no longer recognizes the circuit, reload the dashboard.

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
