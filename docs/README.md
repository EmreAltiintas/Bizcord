# Bizcord User Service: System Integration, Compulsory Assignment 2

This folder documents how the User Service is integrated with the rest of the system (weeks 43 to 47): API gateway, reliability, security and Vault, saga, logging sidecar and GraphQL.

## Architecture

```mermaid
flowchart LR
    client([Client / curl])
    subgraph compose [docker compose network]
        gw[api-gateway<br/>Ocelot, :8080]
        us[user-service<br/>ASP.NET Core, REST + GraphQL]
        mq[(RabbitMQ)]
        ch[channel-stub]
        st[streaming-stub]
        vault[(Vault dev server)]
        init[vault-init<br/>one-shot]
        fl[fluentd<br/>logging sidecar]
    end
    client -->|HTTP :8080, JWT| gw
    gw -->|HTTP, user-service:8080| us
    us <-->|Rebus: saga commands and replies| mq
    mq <--> ch
    mq <--> st
    us <-->|EasyNetQ: MessagePostedEvent| mq
    init -->|seed key, policy, app token| vault
    gw -.->|read JWT key at startup| vault
    us -.->|read JWT key at startup| vault
    fl -.->|tails container logs| gw
    fl -.-> us
```

Only the gateway (`:8080`), Vault (`127.0.0.1:8200`) and RabbitMQ (`:5672`, `:15672`) are published on the host. The user service has no published port.

## Status per task

| # | Task | Where | Status |
|---|---|---|---|
| 1 | Gateway T01, routing | [gateway.md](gateway.md) | Done |
| 2 | Gateway T02, authorization | [gateway.md](gateway.md) | Done |
| 3 | Reliability T01, failure points | [reliability.md](reliability.md), [FAILURE_POINTS.md](../apps/user-profiles-microservice/FAILURE_POINTS.md) | Done |
| 4 | Reliability T02, measures | [reliability.md](reliability.md) | Done. Handler retry and circuit breaker are covered by unit tests only |
| 5 | Security T01, East/West | [security-and-vault.md](security-and-vault.md) | Done, with limits listed there |
| 6 | Security T02, Vault | [security-and-vault.md](security-and-vault.md) | Done for the JWT key. Dev mode Vault |
| 7 | Data management T01, saga design | [saga.md](saga.md), [SAGA-DESIGN.md](../apps/user-profiles-microservice/SAGA-DESIGN.md) | Done |
| 8 | Data management T02, saga with Rebus | [saga.md](saga.md) | Done. Saga state is in memory |
| 9 | Maintainability T01, logging sidecar | [logging-sidecar.md](logging-sidecar.md) | Done |
| 10 | Maintainability T02, GraphQL | [graphql.md](graphql.md) | Done |

Older analysis: [analysis-and-design.md](analysis-and-design.md).

## Prerequisites

- Docker with Compose v2
- A POSIX shell with `curl` (Git Bash on Windows works)
- Free host ports: 8080, 8200, 5672, 15672
- .NET 8 SDK only if you want to run the unit tests

## Run

```bash
cd apps/user-profiles-microservice
docker compose up -d --build
docker compose ps
```

`vault-init` shows as `Exited (0)`. That is expected, it is a one-shot job. Wait about 20 seconds, then:

```bash
curl -s localhost:8080/health/user-service/ready
```

Expected: `Healthy`.

Stop with `docker compose down`. Add `-v` to also delete the Vault key volume and the log position file.

## Dev-only values

Nothing in this repository is a real secret.

| Value | Where | Note |
|---|---|---|
| `dev-only-root-token` | `docker-compose.yaml` | Root token of the Vault dev server. Only `vault-init` uses it |
| `guest` / `guest` | `docker-compose.yaml` | RabbitMQ default login |
| JWT signing key | Not in the repo | Generated randomly by `vault-init` on every fresh start and stored in Vault |
| Vault app token | Not in the repo | Created by `vault-init`, written to a shared Docker volume |

Vault runs in dev mode: data is in memory, there is no TLS, and it starts unsealed. Restarting the `vault` container loses the key. See the limits in [security-and-vault.md](security-and-vault.md#limits-1).

## Helper used in the verify steps

Every verify section uses this shell function to get a token from the gateway's faucet. The faucet signs any claims you ask for. It is a teaching tool and not an identity provider.

```bash
tok() { curl -s -X POST localhost:8080/faucet -H "Content-Type: application/json" \
  -d "{\"claims\":$1}" | sed -n 's/.*"value":"\([^"]*\)".*/\1/p'; }
```

## Run the unit tests

```bash
cd apps/user-profiles-microservice
dotnet test UserService.sln
```

`MessagePostedIntegrationTests` needs RabbitMQ on `localhost:5672` and no other `user-service` consuming the same queue. Run `docker compose up -d rabbitmq` and `docker compose stop user-service` first, otherwise that one test fails (the running service takes the message). With that, all tests pass: 156 in total.

## Index

- [gateway.md](gateway.md): routing and authorization in the gateway
- [reliability.md](reliability.md): failure points and measures
- [security-and-vault.md](security-and-vault.md): East/West security and Vault
- [saga.md](saga.md): ban saga on Rebus
- [logging-sidecar.md](logging-sidecar.md): Fluentd sidecar
- [graphql.md](graphql.md): GraphQL presentation layer
