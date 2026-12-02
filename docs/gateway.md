# API Gateway (week 43)

Tasks: T01 routing configuration, T02 authorization in the gateway.

## Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| Ocelot, taken from the course gateway (`apps/api-gateway`) | It is the gateway the course provides. Routes are JSON files, so they are easy to review | YARP: more flexible but not the course tool. A hand written reverse proxy: more code and no benefit |
| The gateway lives in this repo | The stack must start with one command and the routes must be reviewable | Keeping it in a separate clone: the routes would not be in the repo |
| One route file for the service: `src/Configuration/ocelot.user-service.json` | Ocelot merges all `ocelot.*.json` files at startup | One file per endpoint |
| Downstream host is the Compose service name `user-service:8080` | Works on the Compose network, no `host.docker.internal` | Publishing the service port: would let clients bypass the gateway |
| Authentication in the gateway and again in the service | Defence in depth, see [security-and-vault.md](security-and-vault.md) | Gateway only |
| JWT key read from Vault at startup | No key in `appsettings` | Key in an environment variable |
| `X-UserId` is removed from incoming requests and set from the `sub` claim | A client must not be able to send its own user id | Trusting the header |
| Changed `PUT` and `DELETE /users/me` to use `Claims[sub]` as the downstream id | A user can only change their own profile | Id in the path from the client |

## Routes

```mermaid
flowchart LR
    c([Client]) --> gw{api-gateway :8080}
    gw -->|"/faucet (public)"| faucet[token faucet]
    gw -->|"/users/me<br/>scope read or write"| me["/api/user-profiles/me, /api/user-profiles"]
    gw -->|"/internal/**<br/>role internal-service"| internal["/api/user-profiles/**"]
    gw -->|"/graphql<br/>any valid token"| gql["/graphql"]
    gw -->|"/health/user-service/*<br/>public"| health["/health/live, /health/ready"]
```

| Upstream (gateway) | Method | Downstream (user-service) | Requirement in the gateway |
|---|---|---|---|
| `/faucet` | POST | handled by the gateway | none (public) |
| `/health/user-service/live`, `/ready` | GET | `/health/live`, `/health/ready` | none (public) |
| `/users/me` | GET | `/api/user-profiles/me` | scope `user-profiles.read` |
| `/users/me` | POST | `/api/user-profiles` | scope `user-profiles.write` |
| `/users/me` | PUT, DELETE | `/api/user-profiles/{sub}` | scope `user-profiles.write` |
| `/internal/users` | GET | `/api/user-profiles` | role `internal-service` |
| `/internal/users/{id}` | GET | `/api/user-profiles/{id}` | role `internal-service` |
| `/internal/users/{id}/ban`, `/unban` | POST | `/api/user-profiles/{id}/ban`, `/unban` | role `internal-service` |
| `/internal/sagas/{sagaId}` | GET | `/api/user-profiles/sagas/{sagaId}` | role `internal-service` |
| `/graphql` | GET, POST | `/graphql` | valid token. The service applies the policies per field |

Tokens are validated for signature and lifetime. There is no `iss` or `aud` check, because the faucet does not set them.

## How to run

See [README.md](README.md#run). The gateway listens on `http://localhost:8080`. Swagger for the faucet is at `http://localhost:8080/swagger`.

| Setting | Value |
|---|---|
| Port | 8080 |
| `VAULT_ADDR` | `http://vault:8200` |
| `VAULT_TOKEN_FILE` | `/vault-shared/app-token` |
| Route file | `apps/api-gateway/src/Configuration/ocelot.user-service.json` |

After editing a route file, run `docker compose up -d --build api-gateway`. The files are copied into the image.

## How to verify

Run `tok` from the [README](README.md#helper-used-in-the-verify-steps) first.

```bash
U=22222222-2222-2222-2222-222222222222
M=33333333-3333-3333-3333-333333333333
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write user-profiles.read\"}")
TM=$(tok "{\"sub\":\"$M\",\"role\":\"internal-service\"}")
```

| Step | Command | Expected |
|---|---|---|
| Public route works | `curl -s localhost:8080/health/user-service/ready` | `Healthy` |
| No token is rejected | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/users/me` | `401` |
| Invalid token is rejected | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/users/me -H "Authorization: Bearer abc"` | `401` |
| Create own profile | `curl -s -w " %{http_code}\n" -X POST localhost:8080/users/me -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"displayName":"Emre"}'` | `201` and the profile JSON |
| Read own profile | `curl -s -w " %{http_code}\n" localhost:8080/users/me -H "Authorization: Bearer $TU"` | `200` and `{"userId":"2222..."}` |
| User token on an internal route | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/internal/users -H "Authorization: Bearer $TU"` | `403` |
| Internal token on an internal route | `curl -s -w " %{http_code}\n" localhost:8080/internal/users -H "Authorization: Bearer $TM"` | `200` and a JSON array |
| Direct call to the service port | `curl -s -m 3 -o /dev/null -w "%{http_code}\n" localhost:5084/health/live` | `000` (connection refused, the port is not published) |

Note: the ban and saga routes are verified in [saga.md](saga.md), GraphQL in [graphql.md](graphql.md).

## Limits

- The faucet signs any claims. A real system needs an identity provider.
- No rate limiting, caching or load balancing is configured in Ocelot.
- The gateway has one downstream instance per route.
