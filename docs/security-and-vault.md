# Security and Vault (week 45)

Tasks: T01 East/West security, T02 HashiCorp Vault.

## T01: East/West security

East/West traffic is service-to-service traffic inside the system. North/South traffic is client to gateway.

### Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| The user service has no published port. Only the gateway reaches it over the Compose network | An internal service must not be callable freely. Network isolation is the first layer | Publishing the port and relying on JWT only: works, but exposes the service |
| The service validates the JWT itself (HS256, signature and lifetime) | A call that bypasses the gateway, for example from another container, is still rejected | Trusting the network: any container on the network could call it |
| Role `internal-service` for service-to-service calls, scopes `user-profiles.read` and `user-profiles.write` for end users | Separates internal and external endpoints | One role for everything |
| Profile id is the token `sub`. The service rejects a path id that differs from `sub` | A direct call cannot change another user's profile | Id from the body |
| `X-UserId` must equal `sub` | The header comes from the gateway, and the service double checks it | Trusting the header |
| Shared symmetric key (HS256) | Matches the course gateway and the faucet | Asymmetric keys with an identity provider: better, needs an issuer |

Policies are in `apps/user-profiles-microservice/src/UserService.Api/AuthorizationPolicies.cs`. The endpoint to requirement table is in `apps/user-profiles-microservice/SECURITY.md`.

### How to verify

Start the stack and define `tok` as in the [README](README.md#helper-used-in-the-verify-steps).

```bash
U=22222222-2222-2222-2222-222222222222
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write user-profiles.read\"}")
TM=$(tok '{"sub":"33333333-3333-3333-3333-333333333333","role":"internal-service"}')
```

1. The service port is closed on the host:
   ```bash
   curl -s -m 3 -o /dev/null -w "%{http_code}\n" localhost:5084/health/live
   ```
   Expected: `000`.
2. A container on the same network that skips the gateway and sends no token is rejected by the service:
   ```bash
   docker run --rm --network user-profiles-microservice_default curlimages/curl:8.10.1 \
     -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles
   ```
   Expected: `401`.
3. The same container with a user token (no role) gets 403, and with the internal role gets 200:
   ```bash
   docker run --rm --network user-profiles-microservice_default curlimages/curl:8.10.1 \
     -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles -H "Authorization: Bearer $TU"
   docker run --rm --network user-profiles-microservice_default curlimages/curl:8.10.1 \
     -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles -H "Authorization: Bearer $TM"
   ```
   Expected: `403` then `200`.
4. A token signed with another key is rejected. This is covered by `EndpointSecurityTests.Internal_TokenSignedWithWrongKey_Returns401` (`dotnet test`).
5. Through the gateway: no token gives 401, a user token on `/internal/users` gives 403 (see [gateway.md](gateway.md#how-to-verify)).

The compose network is named after the folder, `user-profiles-microservice_default`. Check with `docker network ls` if you run the stack from a different folder name.

### Limits

- The gateway and the service share one symmetric key. Whoever holds the key can mint any token, and the faucet does exactly that.
- No `iss` or `aud` validation.
- The network between containers is plain HTTP.
- RabbitMQ still uses `guest/guest` and the AMQP port 5672 is published on the host for local tests.
- Saga messages on RabbitMQ are not authenticated per service.

## T02: HashiCorp Vault

### What is in Vault

The JWT signing key, at `secret/user-profiles`, field `jwt-signing-key`. It is the only real secret in the system. There is no database. The RabbitMQ login is the broker default and is marked as dev only.

### Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| Vault dev server in Compose, seeded by a one-shot `vault-init` | `docker compose up` gives a working system with no manual steps | The file storage Vault in `infra/vault` (init, unseal, token by hand): closer to production, but needs manual steps and was not repeatable in one command |
| The key is generated randomly by `vault-init` | No secret value in the repo at all | A fixed demo key in the init script |
| App token is written to a shared volume and read via `VAULT_TOKEN_FILE` | No app token in the compose file or in environment variables | `VAULT_TOKEN` in compose |
| The app token has a read-only policy on `secret/data/user-profiles` only | Least privilege | Using the root token in the services |
| The key is read once at startup into configuration | Simple, no per request calls | Reading on every request, or a Vault agent |
| The service refuses to start without the key | Fail fast | A fallback key |

Files: `infra/vault/dev-init.sh` (seeding), `apps/user-profiles-microservice/src/UserService.Api/Vault/` and `apps/api-gateway/src/Vault/` (client). `appsettings.json` only holds the path, field, timeout and retry settings.

### Environment variables

| Variable | Service | Value in compose |
|---|---|---|
| `VAULT_ADDR` | user-service, api-gateway | `http://vault:8200` |
| `VAULT_TOKEN_FILE` | user-service, api-gateway | `/vault-shared/app-token` |
| `VAULT_TOKEN` | optional, used instead of the file | not set |
| `Vault__Enabled` | optional | `true` by default. `false` skips Vault (tests only) |

The Vault UI is at `http://localhost:8200` (dev root token `dev-only-root-token`, dev only).

### How to start and seed

Nothing manual. `docker compose up -d --build` starts `vault`, then runs `vault-init`, which:

1. waits for Vault
2. writes a random `jwt-signing-key` to `secret/user-profiles` if none exists
3. writes the policy `user-profiles-read`
4. creates a token with that policy (720 h TTL) and writes it to `/vault-shared/app-token`

`user-service` and `api-gateway` wait for `vault-init` to finish successfully.

### How to verify

1. The init job ran and the services loaded the key:
   ```bash
   cd apps/user-profiles-microservice
   docker compose logs vault-init user-service api-gateway | grep -E "Generated|App token|Loaded"
   ```
   Expected lines: `Generated a new JWT signing key`, `App token written`, `Loaded Jwt:SigningKey from Vault path ...` and `Loaded AuthenticationProviderKey from Vault path ...`. The key value is not printed.
2. The secret is in Vault (the value is hidden here):
   ```bash
   docker exec -e VAULT_ADDR=http://127.0.0.1:8200 -e VAULT_TOKEN=dev-only-root-token bizcord-vault \
     vault kv get -mount=secret user-profiles | sed 's/\(jwt-signing-key *\).*/\1<hidden>/'
   ```
3. No key in the repo files. Run from the repository root:
   ```bash
   git grep -n -i -E "signingkey|AuthenticationProviderKey" -- 'apps/*appsettings*.json' 'apps/**/docker-compose.yaml'
   ```
   Expected: no output (exit code 1). The test project has a key for unit tests only (`TestTokens.cs`).
4. The app token can read the one path and nothing else:
   ```bash
   docker run --rm -v user-profiles-microservice_vault-shared:/s:ro --network user-profiles-microservice_default curlimages/curl:8.10.1      sh -c 'curl -s -o /dev/null -w "allowed path: %{http_code}
" -H "X-Vault-Token: $(cat /s/app-token)" http://vault:8200/v1/secret/data/user-profiles; curl -s -o /dev/null -w "other path: %{http_code}
" -H "X-Vault-Token: $(cat /s/app-token)" http://vault:8200/v1/secret/data/other'
   ```
   Expected: `allowed path: 200`, `other path: 403`.
5. The service fails without Vault. Stop Vault and start a new service container:
   ```bash
   docker compose stop vault
   docker compose up -d --no-deps --force-recreate user-service
   sleep 25; docker compose logs user-service | grep VaultException | head -1
   ```
   Expected: `Vault is unreachable (HttpRequestException) after 3 attempts.` and the container is not running. Restore with:
   ```bash
   docker compose up -d
   docker compose restart api-gateway
   ```
   Vault in dev mode starts empty, so `vault-init` generates a new key. The running gateway still has the old key and must be restarted to read the new one. Without that, tokens from the faucet get 401 from the service.

### Limits

- Dev mode: in memory, no TLS, unsealed. A restart of the Vault container loses the key, and `vault-init` then generates a new one. Restart `api-gateway` and `user-service` after that, because both read the key only at startup.
- The key is read once at startup. Changing it in Vault needs a restart of the services.
- The app token is valid for 720 hours and is not renewed.
- `dev-only-root-token` is in `docker-compose.yaml`. It is a dev value.
- The older file-storage Vault setup (`infra/vault/setup.sh`, `verify.sh`, `apps/user-profiles-microservice/VAULT.md`) is kept for reference. It is not used by `docker compose up` and conflicts with it on port 8200 and the container name `bizcord-vault`.
