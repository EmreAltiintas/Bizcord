# API Gateway (week 43)

Task 01: routing configuration. Task 02: authorization in the gateway.

## Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| Ocelot, copied from the course gateway to `apps/api-gateway` | It is the course tool and the routes are JSON files in this repo | YARP, a hand written proxy |
| Routes in one file, `src/Configuration/ocelot.user-service.json` | Ocelot merges all `ocelot.*.json` files | One file per endpoint |
| Downstream host is the Compose service name `user-service:8080` | The service needs no published port, so clients cannot bypass the gateway | Publishing the service port |
| Token validation in the gateway and again in the service | If the gateway is bypassed, the service still rejects the call | Gateway only |
| JWT key read from Vault at startup | No key in `appsettings` | Environment variable |
| Gateway removes `X-UserId` from the request and sets it from the `sub` claim | A client cannot send its own user id | Trusting the header |
| `PUT` and `DELETE /users/me` use `sub` as the id in the downstream path | A user can only change their own profile | Id from the client |

## Routes

```mermaid
flowchart LR
    c([Client]) --> gw{api-gateway}
    gw -->|"/faucet, /health/user-service/*<br/>public"| pub[gateway / health]
    gw -->|"/users/me<br/>scope"| me[user-service]
    gw -->|"/internal/**<br/>role internal-service"| int[user-service]
    gw -->|"/graphql<br/>valid token"| gql[user-service]
```

| Gateway route | Method | Service endpoint | Requirement |
|---|---|---|---|
| `/faucet` | POST | handled by the gateway | none |
| `/health/user-service/live`, `/ready` | GET | `/health/live`, `/health/ready` | none |
| `/users/me` | GET | `/api/user-profiles/me` | scope `user-profiles.read` |
| `/users/me` | POST | `/api/user-profiles` | scope `user-profiles.write` |
| `/users/me` | PUT, DELETE | `/api/user-profiles/{sub}` | scope `user-profiles.write` |
| `/internal/users` | GET | `/api/user-profiles` | role `internal-service` |
| `/internal/users/{id}` | GET | `/api/user-profiles/{id}` | role `internal-service` |
| `/internal/users/{id}/ban`, `/unban` | POST | `/api/user-profiles/{id}/ban`, `/unban` | role `internal-service` |
| `/internal/sagas/{sagaId}` | GET | `/api/user-profiles/sagas/{sagaId}` | role `internal-service` |
| `/graphql` | GET, POST | `/graphql` | valid token. The service checks role and scope per field |

Tokens are checked for signature and lifetime. There is no `iss` or `aud` check, because the faucet does not set them.

## Run

The gateway is part of the stack, see [README.md](README.md#run). It listens on `http://localhost:8080`. After you edit a route file, run `docker compose up -d --build api-gateway`.

## Verify

Define `tok` from the [README](README.md#token-helper), then:

```bash
U=22222222-2222-2222-2222-222222222222
M=33333333-3333-3333-3333-333333333333
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write user-profiles.read\"}")
TM=$(tok "{\"sub\":\"$M\",\"role\":\"internal-service\"}")
```

| Step | Command | Expected |
|---|---|---|
| Public route | `curl -s localhost:8080/health/user-service/ready` | `Healthy` |
| No token | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/users/me` | `401` |
| Invalid token | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/users/me -H "Authorization: Bearer abc"` | `401` |
| Create own profile | `curl -s -w " %{http_code}\n" -X POST localhost:8080/users/me -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"displayName":"Emre"}'` | `201` and the profile |
| Read own profile | `curl -s -w " %{http_code}\n" localhost:8080/users/me -H "Authorization: Bearer $TU"` | `200` |
| User token on internal route | `curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/internal/users -H "Authorization: Bearer $TU"` | `403` |
| Internal token on internal route | `curl -s -w " %{http_code}\n" localhost:8080/internal/users -H "Authorization: Bearer $TM"` | `200` and a JSON array |
| Service port | `curl -s -m 3 -o /dev/null -w "%{http_code}\n" localhost:5084/health/live` | `000` (not published) |

Ban and saga routes are verified in [saga.md](saga.md), GraphQL in [graphql.md](graphql.md).

## Limits

- The faucet signs any claims. A real system needs an identity provider.
- No rate limiting, caching or load balancing.
