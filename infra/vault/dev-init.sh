#!/bin/sh
# Seeds the Vault dev server that docker compose starts. Dev only.
# - generates a random JWT signing key if none exists (nothing secret is stored in the repo)
# - writes a read-only policy for secret/data/user-profiles
# - creates an app token and writes it to /vault-shared/app-token for the services
set -eu

export VAULT_ADDR="${VAULT_ADDR:-http://vault:8200}"

for _ in $(seq 1 30); do
  vault status >/dev/null 2>&1 && break
  sleep 1
done

if ! vault kv get -field=jwt-signing-key secret/user-profiles >/dev/null 2>&1; then
  key=$(head -c 48 /dev/urandom | base64 | tr -d '\n=+/')
  vault kv put secret/user-profiles jwt-signing-key="$key" >/dev/null
  echo "Generated a new JWT signing key in secret/user-profiles"
else
  echo "JWT signing key already present in secret/user-profiles"
fi

vault policy write user-profiles-read - >/dev/null <<'POLICY'
path "secret/data/user-profiles" {
  capabilities = ["read"]
}
POLICY

vault token create -policy=user-profiles-read -no-default-policy -ttl=720h -field=token > /vault-shared/app-token
chmod 644 /vault-shared/app-token
echo "App token written to /vault-shared/app-token"
