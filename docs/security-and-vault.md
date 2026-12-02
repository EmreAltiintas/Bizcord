# Security and Vault (week 45)

Task 01: East/West security. Task 02: HashiCorp Vault.

## Task 01: East/West security

East/West traffic is service-to-service traffic inside the system.

### Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| The user service has no published port. Only the gateway reaches it on the Compose network | An internal service must not be callable freely | Publishing the port and relying on JWT only |
| The service validates the JWT itself (HS256, signature and lifetime) | A call that skips the gateway is still rejected | Trusting the network |
| Role `internal-service` for service calls, scopes `user-profiles.read` and `user-profiles.write` for users | Separates internal and external endpoints | One role for everything |
| The profile id is the token `sub`. A different id in the path is rejected | A direct call cannot change another user's profile | Id from the body |
| `X-UserId` must equal `sub` | The gateway sets it, the service double checks | Trusting the header |
| One shared symmetric key | Matches the course gateway and faucet | Asymmetric keys with an identity provider |

Policies are in `apps/user-profiles-microservice/src/UserService.Api/AuthorizationPolicies.cs`. The endpoint table is in `apps/user-profiles-microservice/SECURITY.md`.

### Verify

Define `tok` from the [README](README.md#token-helper), then:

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
2. A container on the same network that skips the gateway is checked by the service. No token, user token, internal token:
   ```bash
   N=user-profiles-microservice_default
   docker run --rm --network $N curlimages/curl:8.10.1 -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles
   docker run --rm --network $N curlimages/curl:8.10.1 -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles -H "Authorization: Bearer $TU"
   docker run --rm --network $N curlimages/curl:8.10.1 -s -o /dev/null -w "%{http_code}\n" http://user-service:8080/api/user-profiles -H "Authorization: Bearer $TM"
   ```
   Expected: `401`, `403`, `200`. The network is named after the folder. Check `docker network ls` if yours differs.
3. A token signed with another key is rejected. This is the test `EndpointSecurityTests.Internal_TokenSignedWithWrongKey_Returns401`.
4. Through the gateway the same rules apply, see [gateway.md](gateway.md#verify).

### Limits

- The gateway and the service share one key. Anyone with the key can create any token, which is what the faucet does.
- No `iss` or `aud` check.
- Traffic between containers is plain HTTP.
- RabbitMQ uses `guest/guest`, and its port 5672 is published for local tests.
- Saga messages are not authenticated per service.

## Task 02: HashiCorp Vault

### What is in Vault

The JWT signing key, at `secret/user-profiles`, field `jwt-signing-key`. It is the only real secret. There is no database.

### Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| Vault dev server in Compose, seeded by a one-shot `vault-init` | `docker compose up` works with no manual steps | The file storage Vault in `infra/vault` (manual init and unseal) |
| `vault-init` generates the key randomly | No secret value in the repo | A fixed demo key |
| The app token goes to a shared volume and is read from `VAULT_TOKEN_FILE` | No app token in compose or environment | `VAULT_TOKEN` in compose |
| The app token has a read-only policy on one path | Least privilege | Root token in the services |
| The key is read once at startup | Simple | A read on every request, a Vault agent |
| The service refuses to start without the key | Fail fast | A fallback key |

Code: `infra/vault/dev-init.sh` (seeding), `apps/user-profiles-microservice/src/UserService.Api/Vault/` and `apps/api-gateway/src/Vault/` (client). `appsettings.json` only has the path, field, timeout and retry settings.

### Environment variables

| Variable | Used by | Value in compose |
|---|---|---|
| `VAULT_ADDR` | user-service, api-gateway | `http://vault:8200` |
| `VAULT_TOKEN_FILE` | user-service, api-gateway | `/vault-shared/app-token` |
| `VAULT_TOKEN` | optional, instead of the file | not set |
| `Vault__Enabled` | tests and local runs | `true`. `false` skips Vault |

The Vault UI is at `http://localhost:8200`. The dev token is `dev-only-root-token`.

### Start and seed

Nothing manual. `docker compose up -d --build` starts `vault` and then `vault-init`, which writes a random key, a read-only policy and an app token (720 hours) to the shared volume. `user-service` and `api-gateway` wait for it to finish.

### Verify

1. The init job ran and both services loaded the key:
   ```bash
   cd apps/user-profiles-microservice
   docker compose logs vault-init user-service api-gateway | grep -E "Generated|App token|Loaded"
   ```
   Expected: `Generated a new JWT signing key`, `App token written`, `Loaded Jwt:SigningKey from Vault` and `Loaded AuthenticationProviderKey from Vault`. The value is not printed.
2. The secret is in Vault (value hidden):
   ```bash
   docker exec -e VAULT_ADDR=http://127.0.0.1:8200 -e VAULT_TOKEN=dev-only-root-token bizcord-vault \
     vault kv get -mount=secret user-profiles | sed 's/\(jwt-signing-key *\).*/\1<hidden>/'
   ```
3. No key in the repo files. Run from the repository root:
   ```bash
   git grep -n -i -E "signingkey|AuthenticationProviderKey" -- 'apps/*appsettings*.json' 'apps/**/docker-compose.yaml'
   ```
   Expected: no output. The test project has its own key for unit tests (`TestTokens.cs`).
4. The app token can read one path and nothing else:
   ```bash
   docker run --rm -v user-profiles-microservice_vault-shared:/s:ro --network user-profiles-microservice_default curlimages/curl:8.10.1 \
     sh -c 'curl -s -o /dev/null -w "allowed path: %{http_code}\n" -H "X-Vault-Token: $(cat /s/app-token)" http://vault:8200/v1/secret/data/user-profiles; curl -s -o /dev/null -w "other path: %{http_code}\n" -H "X-Vault-Token: $(cat /s/app-token)" http://vault:8200/v1/secret/data/other'
   ```
   Expected: `allowed path: 200`, `other path: 403`.
5. The service does not start without Vault:
   ```bash
   docker compose stop vault
   docker compose up -d --no-deps --force-recreate user-service
   sleep 25; docker compose logs user-service | grep VaultException | head -1
   ```
   Expected: `Vault is unreachable (HttpRequestException) after 3 attempts.` Restore with:
   ```bash
   docker compose up -d
   docker compose restart api-gateway
   ```
   Dev Vault starts empty, so a new key is generated. The gateway must be restarted to read it. Until then, faucet tokens get 401 from the service.

### Limits

- Dev mode: data is in memory, no TLS, unsealed. Restarting Vault loses the key. After that, restart `api-gateway` and `user-service`.
- The key is read only at startup.
- The app token is not renewed.
- `dev-only-root-token` is in `docker-compose.yaml`.
- The older Vault setup (`infra/vault/setup.sh`, `verify.sh`, `VAULT.md`) is kept for reference. It is not used by compose and uses the same port 8200 and container name.
