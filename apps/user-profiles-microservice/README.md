# Bizcord, User Service

The User Service owns the user profiles bounded context of Bizcord, a Discord/Slack-like
backend built as microservices for a university project. See
[docs/analysis-and-design.md](../../docs/analysis-and-design.md) for the analysis and design.

It communicates in two ways:

- a REST API (synchronous), and
- asynchronous messaging over RabbitMQ using EasyNetQ (publish/subscribe), and the ban saga on Rebus.

## Features

- CRUD for user profiles under `/api/user-profiles`.
- Presence feature: consumes `MessagePostedEvent`, updates the author's last active timestamp
  and publishes `UserActivityRecordedEvent`.

- Ban saga: a moderator bans a user, and the User Service orchestrates removal from channels and ending of calls in other services. See [SAGA-DESIGN.md](SAGA-DESIGN.md).

## Project layout

```
src/UserService.Api          ASP.NET Core Web API: controllers and message subscription
src/UserService.Application  Use cases, repository abstraction, message handler
src/UserService.Domain       Entities, value objects, domain events
src/UserService.Messages     Shared message contracts
src/UserService.Messaging    IMessageClient and IMessageHandler (EasyNetQ implementation)
src/SagaStubs.Worker         Stand-ins for the Channel and Streaming services (ban saga)
tests/                       xUnit tests for each project
docker-compose.yaml          RabbitMQ, the user service and the two saga stubs
Dockerfile                   Multi-stage build of UserService.Api
```

## Prerequisites

- .NET 8 SDK
- Docker

## Run with Docker

One command starts Vault (dev mode), RabbitMQ, the user service, the API gateway, the saga stubs and the Fluentd sidecar:

```bash
docker compose up -d --build
```

- API through the gateway: http://localhost:8080 (the service itself has no published port). Tokens come from `POST /faucet`.
- RabbitMQ management UI: http://localhost:15672 (guest / guest, dev only)

Stop with `docker compose down`. Step by step instructions and verify steps are in `docs/README.md` at the repository root.

## Run the API locally

```bash
docker compose up -d rabbitmq
Vault__Enabled=false Jwt__SigningKey="any-dev-string-at-least-32-characters-long"   dotnet run --project src/UserService.Api --launch-profile http
```

`Vault__Enabled=false` skips Vault and takes the signing key from the environment. This is for local development only. The Docker setup reads the key from Vault. In the Development environment Swagger UI is served at `/swagger`. The RabbitMQ connection string is read from `ConnectionStrings:RabbitMq` and defaults to `host=localhost`.

## Run the tests

```bash
docker compose up -d rabbitmq
dotnet test
```

The integration test needs a running RabbitMQ.
