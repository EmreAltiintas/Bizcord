# Logging sidecar (week 47)

Task: T01 logging sidecar.

## Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| Fluentd as a separate container that reads the other containers' logs (the Sidecar pattern) | The services only write to stdout. Log collection and forwarding are kept out of the application code | A logging library in each service that sends to a log store: couples the code to the log backend |
| Docker `json-file` logging driver on every service, shared through a Compose anchor | Fluentd can tail the files that Docker writes | The `fluentd` Docker logging driver: Docker then needs Fluentd running before any container starts |
| Fluentd tails `/var/lib/docker/containers/*/*-json.log` (mounted read only) | One config covers all containers, including new ones | One tail per service |
| The "central system" is Fluentd's own stdout | No log store exists in the project. This shows collection and forwarding | Elasticsearch or Loki: more containers for no extra learning |
| A `grep` filter drops Fluentd's own output lines | Fluentd's stdout is also a Docker log file, so it would read itself forever | None, the loop is real |
| A named volume `fluentd-pos` holds the read positions | A restart does not replay or lose lines | No position file |

Config: `apps/user-profiles-microservice/fluentd/fluent.conf`. The service is `fluentd` in `docker-compose.yaml` (image `fluent/fluentd:v1.17-1`, runs as root because the log files are only readable by root).

## Limits

- Fluentd reads host paths, so this only works where `/var/lib/docker/containers` is visible to the Docker daemon (Docker Desktop and Linux).
- Lines are forwarded as raw Docker JSON. They are tagged with the container id, not the service name, and no fields are parsed.
- Output goes to stdout only. Nothing is stored or searchable.
- `read_from_head false`: only lines written after Fluentd starts are collected.

## How to run

Part of the stack, see [README.md](README.md#run). Fluentd starts before the services that log.

## How to verify

1. Fluentd is running:
   ```bash
   cd apps/user-profiles-microservice
   docker compose ps fluentd
   ```
2. Generate log lines in several services. A request through the gateway logs in `api-gateway` and `user-service`:
   ```bash
   curl -s localhost:8080/health/user-service/ready
   curl -s -o /dev/null localhost:8080/users/me
   ```
3. Saga lines from the user service and the stubs appear in Fluentd's output. Run a ban (see [saga.md](saga.md#how-to-verify), scenario A), then:
   ```bash
   docker compose logs fluentd | grep -E "Ban saga .* completed|Removed user .* from all channels|Ended active streams" | cut -c1-200
   ```
   Expected: lines like `bizcord-fluentd  | 2026-... docker.fluentd.log.containers.<container id>-json.log: {"log":"      Ban saga ... completed\n","stream":"stdout"}`. The same events from three containers appear in one stream.
4. Gateway lines also appear. Ocelot logs every request it handles:
   ```bash
   docker compose logs fluentd | grep -c "Ocelot"
   ```
   Expected: a number greater than 0 (Ocelot log lines are forwarded).
