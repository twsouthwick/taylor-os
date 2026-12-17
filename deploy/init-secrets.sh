#!/usr/bin/env bash
# Generates the secrets the Taylor OS + Authelia compose stack needs. Safe to re-run: existing
# values are kept. Requires openssl and docker (set CONTAINER_CLI to use another runtime).
set -euo pipefail
cd "$(dirname "$0")"

CONTAINER_CLI="${CONTAINER_CLI:-docker}"
AUTHELIA_IMAGE="docker.io/authelia/authelia:4.39.15"

for tool in openssl "$CONTAINER_CLI"; do
  command -v "$tool" >/dev/null || { echo "$tool is required." >&2; exit 1; }
done

umask 077
mkdir -p secrets
[ -f .env ] || cp .env.example .env

random() { openssl rand -hex "${1:-32}"; }

new_secret() {
  [ -s "secrets/$1" ] || random 48 > "secrets/$1"
}

env_value() { sed -n "s/^$1=//p" .env | tail -n 1; }

set_env() {
  if [ -z "$(env_value "$1")" ]; then
    printf '%s=%s\n' "$1" "$2" >> .env
  fi
}

new_secret session_secret
new_secret storage_encryption_key
new_secret oidc_hmac_secret

if [ ! -s secrets/oidc_jwks.pem ]; then
  openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out secrets/oidc_jwks.pem 2>/dev/null
fi

set_env POSTGRES_PASSWORD "$(random)"
set_env TAYOS_OIDC_CLIENT_SECRET "$(random)"
set_env DATA_PROTECTION_CERTIFICATE_PASSWORD "$(random)"

# Authelia stores only a hash of the OIDC client secret; Taylor OS gets the plain value from .env.
if [ ! -s secrets/oidc_client_secret_digest ]; then
  digest=$("$CONTAINER_CLI" run --rm "$AUTHELIA_IMAGE" authelia crypto hash generate pbkdf2 \
    --variant sha512 --password "$(env_value TAYOS_OIDC_CLIENT_SECRET)" | sed -n 's/^Digest: //p')
  [ -n "$digest" ] || { echo "Could not hash the OIDC client secret with $AUTHELIA_IMAGE." >&2; exit 1; }
  printf '%s' "$digest" > secrets/oidc_client_secret_digest
fi

# Taylor OS encrypts its Data Protection key ring in PostgreSQL with this certificate. Back it up:
# losing it signs everyone out and makes previously protected data unreadable.
if [ ! -s secrets/dataprotection.pfx ]; then
  openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=Taylor OS Data Protection" \
    -keyout secrets/dataprotection.key -out secrets/dataprotection.crt 2>/dev/null
  openssl pkcs12 -export -inkey secrets/dataprotection.key -in secrets/dataprotection.crt \
    -out secrets/dataprotection.pfx -passout "pass:$(env_value DATA_PROTECTION_CERTIFICATE_PASSWORD)"
  rm secrets/dataprotection.key secrets/dataprotection.crt
  # The app runs as a non-root user; the PFX is protected by the password in .env.
  chmod 644 secrets/dataprotection.pfx
fi

if [ ! -f authelia/users_database.yml ]; then
  echo "Next: create authelia/users_database.yml from authelia/users_database.example.yml."
fi
echo "Secrets are in $(pwd)/secrets and $(pwd)/.env. Keep both private and backed up."
